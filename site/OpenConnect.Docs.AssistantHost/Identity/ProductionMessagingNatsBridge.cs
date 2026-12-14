using System.Buffers;
using System.Text;
using Microsoft.Extensions.Hosting;
using NATS.Client.Core;
using OpenConnect.Hosting.AspNetCore.Messaging;
using OpenConnect.Persistence.EFCore.Context;

namespace OpenConnect.Docs.AssistantHost.Identity;

internal sealed class ProductionMessagingNatsBridge(IServiceScopeFactory scopes, MessagingRealtimeHub hub, IConfiguration configuration)
    : BackgroundService
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private const string Subject = "oc.v1.messaging.durable.>";
    private readonly object _lifecycleLock = new();
    private long _generation;
    private int _ready;
    internal bool IsReady => Volatile.Read(ref _ready) == 1;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        hub.SetDeliveryAvailable(false);
        Volatile.Write(ref _ready, 0);
        var url = configuration["Nats:Url"];
        if (string.IsNullOrWhiteSpace(url))
            throw new InvalidOperationException("messaging_broker_configuration_unavailable");
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            { await RunConnectionAsync(url, stoppingToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch { hub.SetDeliveryAvailable(false); }
            await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken).ConfigureAwait(false);
        }
        hub.SetDeliveryAvailable(false);
    }

    private async Task RunConnectionAsync(string url, CancellationToken stoppingToken)
    {
        using var session = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        long generation;
        lock (_lifecycleLock)
            generation = ++_generation;
        var lost = false;
        void FailClosed()
        {
            lock (_lifecycleLock)
            {
                lost = true;
                if (generation == _generation)
                {
                    Volatile.Write(ref _ready, 0);
                    hub.SetDeliveryAvailable(false);
                }
            }
            try
            { session.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        await using var connection = new NatsConnection(NatsOpts.Default with { Url = url, Name = "openconnect-messaging-delivery" });
        connection.ConnectionDisconnected += (_, _) => { FailClosed(); return ValueTask.CompletedTask; };
        connection.MessageDropped += (_, _) => { FailClosed(); return ValueTask.CompletedTask; };
        connection.ServerError += (_, _) => { FailClosed(); return ValueTask.CompletedTask; };
        await connection.ConnectAsync().ConfigureAwait(false);
        await using var subscription = await connection.SubscribeCoreAsync<byte[]>(Subject, serializer: new RawDeserializer(),
            cancellationToken: session.Token).ConfigureAwait(false);
        await connection.PingAsync(session.Token).ConfigureAwait(false);
        lock (_lifecycleLock)
        {
            if (generation != _generation || lost || session.IsCancellationRequested)
                throw new OperationCanceledException(session.Token);
            hub.SetDeliveryAvailable(true);
            Volatile.Write(ref _ready, 1);
        }
        try
        {
            await foreach (var message in subscription.Msgs.ReadAllAsync(session.Token).ConfigureAwait(false))
            {
                if (message.Data is not { Length: > 0 and <= 65536 })
                    throw new InvalidOperationException("messaging_broker_event_invalid");
                var payload = StrictUtf8.GetString(message.Data);
                await using var scope = scopes.CreateAsyncScope();
                var router = new ProductionMessagingEventRouter(scope.ServiceProvider.GetRequiredService<OpenConnectDbContext>(),
                    hub.PublishToApplicationPrincipalAsync);
                await router.DispatchAsync(message.Subject, payload, session.Token).ConfigureAwait(false);
            }
            throw new InvalidOperationException("messaging_broker_subscription_ended");
        }
        finally { FailClosed(); }
    }

    private sealed class RawDeserializer : INatsDeserialize<byte[]>
    {
        public byte[] Deserialize(in ReadOnlySequence<byte> buffer)
        {
            if (buffer.Length is < 1 or > 65536)
                throw new InvalidDataException("messaging_broker_event_invalid");
            return buffer.ToArray();
        }
    }
}
