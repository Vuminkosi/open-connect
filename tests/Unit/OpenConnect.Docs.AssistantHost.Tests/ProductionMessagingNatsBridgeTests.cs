using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NATS.Client.Core;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Docs.AssistantHost.Identity;
using OpenConnect.Hosting.AspNetCore.Messaging;
using OpenConnect.Persistence.EFCore.Context;
using OpenConnect.Persistence.EFCore.Messaging;
using OpenConnect.Privacy;
using Xunit;

namespace OpenConnect.Docs.AssistantHost.Tests;

public sealed class MessagingNatsBridgeFactAttribute : FactAttribute
{
    public MessagingNatsBridgeFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OPENCONNECT_TEST_MESSAGING_NATS")))
            Skip = "Set OPENCONNECT_TEST_MESSAGING_NATS to a disposable NATS server.";
    }
}

public sealed class MessagingNatsDeniedFactAttribute : FactAttribute
{
    public MessagingNatsDeniedFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OPENCONNECT_TEST_MESSAGING_NATS_DENIED")))
            Skip = "Set OPENCONNECT_TEST_MESSAGING_NATS_DENIED to a disposable broker that denies the messaging subscription.";
    }
}

public sealed class ProductionMessagingNatsBridgeTests
{
    [MessagingNatsDeniedFact]
    public async Task DeniedSubscriptionDoesNotAdmitRealtimeConnections()
    {
        var url = Environment.GetEnvironmentVariable("OPENCONNECT_TEST_MESSAGING_NATS_DENIED")!;
        await using var probe = new NatsConnection(NatsOpts.Default with { Url = url });
        var rejected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        probe.ServerError += (_, _) => { rejected.TrySetResult(); return ValueTask.CompletedTask; };
        await probe.ConnectAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await using var denied = await probe.SubscribeCoreAsync<byte[]>("oc.v1.messaging.durable.>", cancellationToken: timeout.Token);
        await probe.PingAsync(timeout.Token);
        await rejected.Task.WaitAsync(timeout.Token);
        await using var provider = new ServiceCollection().BuildServiceProvider();
        var hub = new MessagingRealtimeHub(Options.Create(new MessagingHostingOptions()));
        hub.SetDeliveryAvailable(false);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Nats:Url"] = url }).Build();
        using var bridge = new ProductionMessagingNatsBridge(provider.GetRequiredService<IServiceScopeFactory>(), hub, config);
        await bridge.StartAsync(timeout.Token);
        try
        {
            var until = DateTime.UtcNow.AddSeconds(5);
            var tenant = new TenantId(Ulid.NewUlid());
            var principal = new PrincipalId(Ulid.NewUlid());
            while (DateTime.UtcNow < until)
            {
                Assert.False(bridge.IsReady);
                Assert.Null(hub.TryRegisterConnection(tenant, principal, null, timeout.Token));
                await Task.Delay(20, timeout.Token);
            }
        }
        finally { await bridge.StopAsync(CancellationToken.None); }
    }

    [MessagingNatsBridgeFact]
    public async Task BrokerDisconnectClosesSocketsAndBlocksAdmissionUntilResubscribed()
    {
        var upstream = new Uri(Environment.GetEnvironmentVariable("OPENCONNECT_TEST_MESSAGING_NATS")!);
        await using var proxy = new InterruptibleProxy(upstream.Host, upstream.Port);
        await using var database = new SqliteConnection("Data Source=:memory:");
        await database.OpenAsync();
        var services = new ServiceCollection();
        services.AddDbContext<OpenConnectDbContext>(options => options.UseSqlite(database));
        await using var provider = services.BuildServiceProvider();
        var cloud = Guid.NewGuid();
        var tenant = CloudTenantIdentity.ToHostTenantId(cloud);
        var application = Guid.NewGuid().ToString("D");
        var principal = new PrincipalId(Ulid.NewUlid());
        var device = new DeviceId(Ulid.NewUlid());
        var conversation = new ConversationId(Ulid.NewUlid());
        var now = DateTimeOffset.UtcNow;
        await using (var setup = provider.CreateAsyncScope())
        {
            var db = setup.ServiceProvider.GetRequiredService<OpenConnectDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.MessagingDevices.Add(new MessagingDeviceEntity
            {
                TenantId = tenant.Value.ToString(),
                ApplicationId = application,
                PrincipalId = principal.Value.ToString(),
                DeviceId = device.Value.ToString(),
                Platform = "Android",
                DisplayName = "test device",
                PublicKeyBase64 = "YQ==",
                KeyFingerprint = "test-fingerprint",
                Status = nameof(DeviceStatus.Verified),
                CreatedAtUtc = now.UtcDateTime,
                LastSeenAtUtc = now.UtcDateTime
            });
            await db.SaveChangesAsync();
            var member = new ConversationParticipant(conversation, ParticipantKind.Human, principal, null,
                ParticipantRole.Owner, ParticipantStatus.Active, 1, JoinedAt: now);
            await new EfMessagingConversationStore<OpenConnectDbContext>(db).CreateConversationAsync(new ConversationRecord(
                tenant, application, conversation, ConversationSecurityProfile.PrivateE2EE, ConversationState.Active, 1, 1, 1, now, [member]));
        }
        var hub = new MessagingRealtimeHub(Options.Create(new MessagingHostingOptions()));
        hub.SetDeliveryAvailable(false);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Nats:Url"] = proxy.Url }).Build();
        using var bridge = new ProductionMessagingNatsBridge(provider.GetRequiredService<IServiceScopeFactory>(), hub, config);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await bridge.StartAsync(timeout.Token);
        MessagingRealtimeHub.RealtimeConnection? first = null;
        MessagingRealtimeHub.RealtimeConnection? recovered = null;
        try
        {
            while (first is null)
            {
                timeout.Token.ThrowIfCancellationRequested();
                first = hub.TryRegisterConnection(tenant, principal, device, timeout.Token, application);
                if (first is null)
                    await Task.Delay(100, timeout.Token);
            }
            Assert.True(bridge.IsReady);
            proxy.Interrupt();
            await Task.Delay(Timeout.InfiniteTimeSpan, first.Token).ContinueWith(_ => { }, CancellationToken.None);
            timeout.Token.ThrowIfCancellationRequested();
            Assert.Equal("delivery_unavailable_replay_required", first.CloseReason);
            Assert.False(bridge.IsReady);
            Assert.Null(hub.TryRegisterConnection(tenant, principal, device, timeout.Token, application));
            await using (var duringOutage = provider.CreateAsyncScope())
            {
                var db = duringOutage.ServiceProvider.GetRequiredService<OpenConnectDbContext>();
                await new EfMessagingConversationStore<OpenConnectDbContext>(db).CommitMessageAsync(new MessageRecord(
                    tenant, conversation, new MessageId(Ulid.NewUlid()), 0, ParticipantKind.Human, principal, null, device,
                    new EncryptedMessageEnvelope("test", 1, "YQ==", "Yg==", "Yw=="), "operation", "digest", now));
            }
            proxy.Resume();
            while (recovered is null)
            {
                timeout.Token.ThrowIfCancellationRequested();
                recovered = hub.TryRegisterConnection(tenant, principal, device, timeout.Token, application);
                if (recovered is null)
                    await Task.Delay(100, timeout.Token);
            }
            Assert.False(recovered.Token.IsCancellationRequested);
            Assert.True(bridge.IsReady);
            await using var replayScope = provider.CreateAsyncScope();
            var context = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([
                new Claim("tenant_id", tenant.Value.ToString()), new Claim("cloud_tenant_id", cloud.ToString("D")),
                new Claim("application_id", application), new Claim(ClaimTypes.NameIdentifier, principal.Value.ToString()),
                new Claim("device_id", device.Value.ToString()), new Claim("scope", "messaging.device")], ProductionAuthenticationHandler.SchemeName))
            };
            var replay = new ProductionMessagingCompositeReplayStore(replayScope.ServiceProvider.GetRequiredService<OpenConnectDbContext>(),
                new HttpContextAccessor { HttpContext = context });
            var events = await replay.ReplayAsync(tenant, application, principal, device, new Dictionary<string, long>(), 20, timeout.Token);
            var missed = Assert.Single(events);
            Assert.Equal(MessagingEventTypes.MessageCommitted, missed.Type);
            Assert.Empty(await replay.ReplayAsync(tenant, application, principal, device,
                new Dictionary<string, long> { [conversation.Value.ToString()] = missed.Sequence }, 20, timeout.Token));
        }
        finally
        {
            if (first is not null)
                hub.UnregisterConnection(first.ConnectionId);
            if (recovered is not null)
                hub.UnregisterConnection(recovered.ConnectionId);
            await bridge.StopAsync(CancellationToken.None);
        }
    }

    [MessagingNatsBridgeFact]
    public async Task BrokerEventsRespectAudienceAndInvalidEventsCloseConnections()
    {
        var url = Environment.GetEnvironmentVariable("OPENCONNECT_TEST_MESSAGING_NATS")!;
        await using var database = new SqliteConnection("Data Source=:memory:");
        await database.OpenAsync();
        var services = new ServiceCollection();
        services.AddDbContext<OpenConnectDbContext>(options => options.UseSqlite(database));
        await using var provider = services.BuildServiceProvider();
        var tenant = new TenantId(Ulid.NewUlid());
        var caller = new PrincipalId(Ulid.NewUlid());
        var recipient = new PrincipalId(Ulid.NewUlid());
        var outsider = new PrincipalId(Ulid.NewUlid());
        var conversation = new ConversationId(Ulid.NewUlid());
        const string app = "app";
        var now = DateTimeOffset.UtcNow;
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenConnectDbContext>();
            await db.Database.EnsureCreatedAsync();
            ConversationParticipant Member(PrincipalId id) => new(conversation, ParticipantKind.Human, id, null,
                ParticipantRole.Member, ParticipantStatus.Active, 1, JoinedAt: now);
            await new EfMessagingConversationStore<OpenConnectDbContext>(db).CreateConversationAsync(new ConversationRecord(
                tenant, app, conversation, ConversationSecurityProfile.PrivateE2EE, ConversationState.Active, 1, 1, 1, now,
                [Member(caller), Member(recipient), Member(outsider)]));
            await new EfMessagingCallStore<OpenConnectDbContext>(db).CreateCallAsync(new MessagingCallRecord(tenant, app,
                new CallId(Ulid.NewUlid()), conversation, ParticipantKind.Human, caller, null, [recipient], CallState.Invited,
                CallMediaSecurityMode.EndpointE2EE, now, now.AddMinutes(1)));
        }
        await using var query = database.CreateCommand();
        query.CommandText = "SELECT PayloadJson FROM MessagingReplayEvents WHERE Type = 'messaging.call.invited'";
        var payload = (string)(await query.ExecuteScalarAsync())!;
        var hub = new MessagingRealtimeHub(Options.Create(new MessagingHostingOptions { UseAuthenticatedApplicationId = true }));
        hub.SetDeliveryAvailable(false);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Nats:Url"] = url }).Build();
        using var bridge = new ProductionMessagingNatsBridge(provider.GetRequiredService<IServiceScopeFactory>(), hub, config);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await bridge.StartAsync(timeout.Token);
        MessagingRealtimeHub.RealtimeConnection? callerConnection = null;
        try
        {
            while (callerConnection is null)
            {
                timeout.Token.ThrowIfCancellationRequested();
                callerConnection = hub.TryRegisterConnection(tenant, caller, null, timeout.Token, app);
                if (callerConnection is null)
                    await Task.Delay(100, timeout.Token);
            }
            using var outsiderConnection = hub.RegisterConnection(tenant, outsider, null, timeout.Token, app);
            await using var publisher = new NatsConnection(NatsOpts.Default with { Url = url });
            await publisher.ConnectAsync();
            var subject = $"oc.v1.messaging.durable.{tenant.Value}.{conversation.Value}";
            await publisher.PublishAsync(subject, Encoding.UTF8.GetBytes(payload), serializer: new RawSerializer(), cancellationToken: timeout.Token);
            var delivered = await callerConnection.Reader.ReadAsync(timeout.Token);
            Assert.Equal(MessagingEventTypes.CallInvited, delivered.Type);
            Assert.False(outsiderConnection.Reader.TryRead(out _));
            await publisher.PublishAsync(subject, Encoding.UTF8.GetBytes(payload.Replace("Invited", "Accepted")),
                serializer: new RawSerializer(), cancellationToken: timeout.Token);
            await Task.Delay(Timeout.InfiniteTimeSpan, callerConnection.Token).ContinueWith(_ => { }, CancellationToken.None);
            Assert.Equal("delivery_unavailable_replay_required", callerConnection.CloseReason);
            Assert.True(outsiderConnection.Token.IsCancellationRequested);
        }
        finally
        {
            if (callerConnection is not null)
                hub.UnregisterConnection(callerConnection.ConnectionId);
            await bridge.StopAsync(CancellationToken.None);
        }
    }

    private sealed class RawSerializer : INatsSerialize<byte[]>
    {
        public void Serialize(IBufferWriter<byte> writer, byte[] value) => writer.Write(value);
    }

    private sealed class InterruptibleProxy : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly ConcurrentDictionary<TcpClient, TcpClient> _connections = new();
        private readonly object _gate = new();
        private readonly Task _accept;
        private readonly string _host;
        private readonly int _port;
        private bool _interrupted;

        internal InterruptibleProxy(string host, int port)
        {
            _host = host;
            _port = port;
            _listener.Start();
            Url = $"nats://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
            _accept = AcceptAsync();
        }
        internal string Url { get; }
        internal void Interrupt()
        {
            lock (_gate)
            {
                _interrupted = true;
                foreach (var pair in _connections)
                { pair.Key.Dispose(); pair.Value.Dispose(); }
            }
        }
        internal void Resume() { lock (_gate) _interrupted = false; }

        private async Task AcceptAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    _ = RelayAsync(client);
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch (SocketException) when (_stop.IsCancellationRequested) { }
        }

        private async Task RelayAsync(TcpClient client)
        {
            using (client)
            using (var upstream = new TcpClient())
            {
                try
                {
                    await upstream.ConnectAsync(_host, _port, _stop.Token);
                    lock (_gate)
                    {
                        if (_interrupted)
                            return;
                        _connections.TryAdd(client, upstream);
                    }
                    var first = client.GetStream().CopyToAsync(upstream.GetStream(), _stop.Token);
                    var second = upstream.GetStream().CopyToAsync(client.GetStream(), _stop.Token);
                    await Task.WhenAny(first, second);
                }
                catch (Exception error) when (error is IOException or SocketException or ObjectDisposedException or OperationCanceledException) { }
                finally { _connections.TryRemove(client, out _); }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            Interrupt();
            await _accept;
            _stop.Dispose();
        }
    }
}
