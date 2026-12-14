using System.Runtime.CompilerServices;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.Services;
using OpenConnect.Abstractions;
using OpenConnect.Client;
using OpenConnect.Components.Blazor;
using OpenConnect.Components.Contracts;
using Xunit;

namespace OpenConnect.Blazor.Tests;

/// <summary>
/// Rendered-component evidence for <see cref="OpenConnectProvider"/> (CF-AT-027):
/// session/registry cascade, child content, no duplicate Mud providers, clean disposal.
/// The host must supply MudThemeProvider, MudPopoverProvider, MudDialogProvider and
/// MudSnackbarProvider (see the MiniComposer.razor header and
/// OpenConnectBlazorServiceCollectionExtensions, which never registers them);
/// these tests supply Mud services only.
/// </summary>
public sealed class OpenConnectProviderRenderTests : OpenConnectBunitContext
{
    public OpenConnectProviderRenderTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddOpenConnectMudServices();
        // No-op keyboard-interception stub (see MiniComposerRenderTests): keeps bUnit sync teardown clean.
        Services.AddSingleton<IKeyInterceptorService, NoopKeyInterceptorService>();
        Services.AddSingleton<IOpenConnectClient>(new FakeOpenConnectClient());
        Services.AddSingleton(new OpenConnectComponentRegistry());
        Services.AddSingleton(NewSession());
    }

    [Fact]
    public void Provider_cascades_session_and_renders_child_content()
    {
        var session = Services.GetRequiredService<ComposerSession>();
        session.BeginSend("hello from provider");

        var cut = RenderProvider(MiniComposerChild(startOpen: true));

        Assert.Equal("dialog", cut.Find(".oc-bubble").GetAttribute("role"));
        Assert.Contains("hello from provider", cut.Find(".oc-bubble-messages").TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public void Provider_does_not_render_mud_providers()
    {
        var cut = RenderProvider(MiniComposerChild(startOpen: true));

        Assert.Empty(cut.FindComponents<MudThemeProvider>());
        Assert.Empty(cut.FindComponents<MudPopoverProvider>());
        Assert.Empty(cut.FindComponents<MudDialogProvider>());
        Assert.Empty(cut.FindComponents<MudSnackbarProvider>());

        // Child still renders: the host (here: the test) owns the Mud providers.
        Assert.Single(cut.FindAll(".oc-bubble"));
    }

    [Fact]
    public async Task Provider_disposes_cleanly_with_active_subscribe_loop()
    {
        var context = new OpenConnectBunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddOpenConnectMudServices();
        context.Services.AddSingleton<IKeyInterceptorService, NoopKeyInterceptorService>();
        context.Services.AddSingleton<IOpenConnectClient>(new FakeOpenConnectClient());
        context.Services.AddSingleton(new OpenConnectComponentRegistry());
        context.Services.AddSingleton(NewSession());
        context.AddPopoverHost();

        var cut = context.Render<OpenConnectProvider>(parameters => parameters
            .Add(p => p.SessionId, Ulid.NewUlid().ToString())
            .Add(p => p.AutoSubscribe, true)
            .Add(p => p.PollInterval, TimeSpan.FromHours(1))
            .Add(p => p.ChildContent, MiniComposerChild(startOpen: true)));

        Assert.Single(cut.FindAll(".oc-bubble"));

        var ex = await Record.ExceptionAsync(async () => await context.DisposeAsync());
        Assert.Null(ex);
    }

    [Fact]
    public async Task Provider_rejects_non_ulid_session_id_with_error_state_and_no_subscription()
    {
        var recordingClient = new RecordingRealtimeOpenConnectClient();
        var session = new ComposerSession();
        var context = new OpenConnectBunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddOpenConnectMudServices();
        context.Services.AddSingleton<IKeyInterceptorService, NoopKeyInterceptorService>();
        context.Services.AddSingleton<IOpenConnectClient>(recordingClient);
        context.Services.AddSingleton(new OpenConnectComponentRegistry());
        context.Services.AddSingleton(session);
        context.AddPopoverHost();

        var cut = context.Render<OpenConnectProvider>(parameters => parameters
            .Add(p => p.SessionId, "not-a-ulid")
            .Add(p => p.AutoSubscribe, true)
            .Add(p => p.PollInterval, TimeSpan.FromMilliseconds(50))
            .Add(p => p.ChildContent, MiniComposerChild(startOpen: true)));

        await Task.Delay(100);

        Assert.Equal(ComposerConnectionState.Error, session.Connection);
        Assert.False(string.IsNullOrWhiteSpace(session.LastError));
        Assert.Empty(recordingClient.HttpSubscribedSessionIds);
        Assert.Empty(recordingClient.WebSocketSubscribedSessionIds);
        Assert.NotNull(cut.Find(".oc-bubble"));

        await context.DisposeAsync();
    }

    [Fact]
    public async Task Provider_subscribes_with_exact_valid_ulid_and_recovers_from_invalid_session_id()
    {
        var recordingClient = new RecordingRealtimeOpenConnectClient();
        var session = new ComposerSession();
        var context = new OpenConnectBunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddOpenConnectMudServices();
        context.Services.AddSingleton<IKeyInterceptorService, NoopKeyInterceptorService>();
        context.Services.AddSingleton<IOpenConnectClient>(recordingClient);
        context.Services.AddSingleton(new OpenConnectComponentRegistry());
        context.Services.AddSingleton(session);
        context.AddPopoverHost();

        var cut = context.Render<OpenConnectProvider>(parameters => parameters
            .Add(p => p.SessionId, "not-a-ulid")
            .Add(p => p.AutoSubscribe, true)
            .Add(p => p.PollInterval, TimeSpan.FromHours(1)));

        Assert.Equal(ComposerConnectionState.Error, session.Connection);
        Assert.Empty(recordingClient.HttpSubscribedSessionIds);
        Assert.Empty(recordingClient.WebSocketSubscribedSessionIds);

        var validUlid = Ulid.NewUlid();
        var validSessionId = validUlid.ToString();
        cut.Render(parameters => parameters
            .Add(p => p.SessionId, validSessionId)
            .Add(p => p.AutoSubscribe, true)
            .Add(p => p.PollInterval, TimeSpan.FromHours(1)));

        cut.WaitForAssertion(() =>
        {
            Assert.Equal(validSessionId, session.SessionId);
            Assert.Contains(new SessionId(validUlid), recordingClient.WebSocketSubscribedSessionIds);
        });

        Assert.All(recordingClient.WebSocketSubscribedSessionIds, id => Assert.Equal(validSessionId, id.Value.ToString()));
        Assert.All(recordingClient.HttpSubscribedSessionIds, id => Assert.Equal(validSessionId, id.Value.ToString()));

        await context.DisposeAsync();
    }

    [Fact]
    public async Task Provider_uses_configured_reconnect_initial_and_max_delay_with_fake_time_provider()
    {
        var timeProvider = new RecordingTimeProvider();
        var options = new OpenConnectClientOptions
        {
            ApiBaseAddress = new Uri("https://gateway.example.test/openconnect/v1/")
        };
        options.Reconnect.Enabled = true;
        options.Reconnect.InitialDelay = TimeSpan.FromMilliseconds(100);
        options.Reconnect.MaxDelay = TimeSpan.FromMilliseconds(200);

        var session = new ComposerSession();
        var context = new OpenConnectBunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddOpenConnectMudServices();
        context.Services.AddSingleton<IKeyInterceptorService, NoopKeyInterceptorService>();
        context.Services.AddSingleton<IOpenConnectClient>(new AlwaysFailingOpenConnectClient());
        context.Services.AddSingleton(options);
        context.Services.AddSingleton<TimeProvider>(timeProvider);
        context.Services.AddSingleton(new OpenConnectComponentRegistry());
        context.Services.AddSingleton(session);
        context.AddPopoverHost();

        var cut = context.Render<OpenConnectProvider>(parameters => parameters
            .Add(p => p.SessionId, Ulid.NewUlid().ToString())
            .Add(p => p.AutoSubscribe, true)
            .Add(p => p.PollInterval, TimeSpan.FromHours(1)));

        await timeProvider.WaitForDelaysAsync(3, TimeSpan.FromSeconds(5));
        await context.DisposeAsync();

        var recorded = timeProvider.RecordedDelays;
        Assert.True(recorded.Count >= 3);
        Assert.Equal(TimeSpan.FromMilliseconds(100), recorded[0]);
        Assert.Equal(TimeSpan.FromMilliseconds(200), recorded[1]);
        Assert.Equal(TimeSpan.FromMilliseconds(200), recorded[2]);
    }

    private static ComposerSession NewSession(string sessionId = "S1")
    {
        var session = new ComposerSession();
        session.AttachSession(sessionId);
        return session;
    }

    private IRenderedComponent<OpenConnectProvider> RenderProvider(
        RenderFragment childContent,
        string? sessionId = null,
        bool autoSubscribe = false)
    {
        this.AddPopoverHost();
        return Render<OpenConnectProvider>(parameters => parameters
            .Add(p => p.SessionId, sessionId)
            .Add(p => p.AutoSubscribe, autoSubscribe)
            .Add(p => p.PollInterval, TimeSpan.FromSeconds(2))
            .Add(p => p.ChildContent, childContent));
    }

    private static RenderFragment MiniComposerChild(bool startOpen) => builder =>
    {
        builder.OpenComponent<MiniComposer>(0);
        builder.AddAttribute(1, nameof(MiniComposer.StartOpen), startOpen);
        builder.CloseComponent();
    };

    private sealed class NoopKeyInterceptorService : IKeyInterceptorService, IDisposable
    {
        public Task SubscribeAsync(IKeyInterceptorObserver observer, KeyInterceptorOptions options) => Task.CompletedTask;

        public Task SubscribeAsync(string elementId, KeyInterceptorOptions options, IKeyDownObserver? keyDown = null, IKeyUpObserver? keyUp = null) => Task.CompletedTask;

        public Task SubscribeAsync(string elementId, KeyInterceptorOptions options, Action<KeyboardEventArgs>? keyDown = null, Action<KeyboardEventArgs>? keyUp = null) => Task.CompletedTask;

        public Task SubscribeAsync(string elementId, KeyInterceptorOptions options, Func<KeyboardEventArgs, Task>? keyDown = null, Func<KeyboardEventArgs, Task>? keyUp = null) => Task.CompletedTask;

        public Task UpdateKeyAsync(IKeyInterceptorObserver observer, KeyOptions options) => Task.CompletedTask;

        public Task UpdateKeyAsync(string elementId, KeyOptions options) => Task.CompletedTask;

        public Task UnsubscribeAsync(IKeyInterceptorObserver observer) => Task.CompletedTask;

        public Task UnsubscribeAsync(string elementId) => Task.CompletedTask;

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeOpenConnectClient : IOpenConnectClient
    {
        public List<string> CreatedTaskMessages { get; } = new();

        public Task<TaskRecord> CreateTaskAsync(CreateTaskRequest request, CancellationToken cancellationToken = default)
        {
            CreatedTaskMessages.Add(request.Message ?? string.Empty);
            return Task.FromResult(new TaskRecord(
                new TaskId(Ulid.NewUlid()),
                new TenantId(Ulid.NewUlid()),
                new PrincipalId(Ulid.NewUlid()),
                AgentRunState.Accepted));
        }

        public Task<TaskRecord> CancelTaskAsync(TaskId taskId, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new TaskRecord(
                taskId,
                new TenantId(Ulid.NewUlid()),
                new PrincipalId(Ulid.NewUlid()),
                AgentRunState.Cancelled));
        }

        public Task<TaskRecord> GetTaskAsync(TaskId taskId, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new TaskRecord(
                taskId,
                new TenantId(Ulid.NewUlid()),
                new PrincipalId(Ulid.NewUlid()),
                AgentRunState.Completed));
        }

        public Task<SessionRecord> GetSessionAsync(SessionId sessionId, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new SessionRecord(
                sessionId,
                new TenantId(Ulid.NewUlid()),
                new PrincipalId(Ulid.NewUlid()),
                DateTimeOffset.UtcNow));
        }

        public Task<IReadOnlyList<CapabilityDescriptor>> GetCapabilitiesAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult<IReadOnlyList<CapabilityDescriptor>>(Array.Empty<CapabilityDescriptor>());
        }

        public async IAsyncEnumerable<EventRecord> SubscribeEventsAsync(
            SessionId sessionId,
            long afterSequence = 0,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask.ConfigureAwait(false);
            yield break;
        }

        public async IAsyncEnumerable<CanonicalAgentEvent> ReplayEventsAsync(
            Guid sessionId,
            long afterSequence = 0,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask.ConfigureAwait(false);
            yield break;
        }
    }

    private sealed class RecordingRealtimeOpenConnectClient : IOpenConnectClient, IRealtimeOpenConnectClient
    {
        public System.Collections.Concurrent.ConcurrentQueue<SessionId> HttpSubscribedSessionIds { get; } = new();
        public System.Collections.Concurrent.ConcurrentQueue<SessionId> WebSocketSubscribedSessionIds { get; } = new();

        public Task<TaskRecord> CreateTaskAsync(CreateTaskRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<TaskRecord> CancelTaskAsync(TaskId taskId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<TaskRecord> GetTaskAsync(TaskId taskId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<SessionRecord> GetSessionAsync(SessionId sessionId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<CapabilityDescriptor>> GetCapabilitiesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<CapabilityDescriptor>>(Array.Empty<CapabilityDescriptor>());

        public async IAsyncEnumerable<EventRecord> SubscribeEventsAsync(
            SessionId sessionId,
            long afterSequence = 0,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            HttpSubscribedSessionIds.Enqueue(sessionId);
            await Task.CompletedTask.ConfigureAwait(false);
            yield break;
        }

        public async IAsyncEnumerable<EventRecord> SubscribeEventsWebSocketAsync(
            SessionId sessionId,
            long afterSequence = 0,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            WebSocketSubscribedSessionIds.Enqueue(sessionId);
            await Task.CompletedTask.ConfigureAwait(false);
            yield break;
        }

        public async IAsyncEnumerable<CanonicalAgentEvent> ReplayEventsAsync(
            Guid sessionId,
            long afterSequence = 0,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask.ConfigureAwait(false);
            yield break;
        }
    }

    private sealed class AlwaysFailingOpenConnectClient : IOpenConnectClient
    {
        public Task<TaskRecord> CreateTaskAsync(CreateTaskRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<TaskRecord> CancelTaskAsync(TaskId taskId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<TaskRecord> GetTaskAsync(TaskId taskId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<SessionRecord> GetSessionAsync(SessionId sessionId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<CapabilityDescriptor>> GetCapabilitiesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<CapabilityDescriptor>>(Array.Empty<CapabilityDescriptor>());

        public IAsyncEnumerable<EventRecord> SubscribeEventsAsync(
            SessionId sessionId,
            long afterSequence = 0,
            CancellationToken cancellationToken = default)
            => throw new HttpRequestException("simulated transient failure");

        public IAsyncEnumerable<CanonicalAgentEvent> ReplayEventsAsync(
            Guid sessionId,
            long afterSequence = 0,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class RecordingTimeProvider : TimeProvider
    {
        private readonly object _gate = new();
        private readonly List<TimeSpan> _delays = new();
        private TaskCompletionSource? _waiter;
        private int _waitTarget;

        public IReadOnlyList<TimeSpan> RecordedDelays
        {
            get
            {
                lock (_gate)
                {
                    return _delays.ToArray();
                }
            }
        }

        public async Task WaitForDelaysAsync(int count, TimeSpan timeout)
        {
            Task waitTask;
            lock (_gate)
            {
                if (_delays.Count >= count)
                    return;
                _waitTarget = count;
                _waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waitTask = _waiter.Task;
            }

            await waitTask.WaitAsync(timeout);
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var shouldFire = false;
            lock (_gate)
            {
                if (_delays.Count < 3)
                {
                    _delays.Add(dueTime);
                    shouldFire = true;
                    if (_waiter is not null && _delays.Count >= _waitTarget)
                    {
                        _waiter.TrySetResult();
                    }
                }
            }

            if (shouldFire)
            {
                _ = Task.Run(() => callback(state));
            }

            return NoopTimer.Instance;
        }

        private sealed class NoopTimer : ITimer
        {
            public static readonly NoopTimer Instance = new();
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
