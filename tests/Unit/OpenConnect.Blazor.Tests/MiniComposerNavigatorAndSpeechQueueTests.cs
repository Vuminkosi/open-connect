using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using MudBlazor;
using OpenConnect.Abstractions;
using OpenConnect.Client;
using OpenConnect.Components.Blazor;
using OpenConnect.Components.Contracts;
using Xunit;

namespace OpenConnect.Blazor.Tests;

/// <summary>
/// Regression tests for #150 (repeated identical navigator.action events and observed JS failures)
/// and #151 (synchronized speech queue enqueue/drain and race-safe CTS cancellation).
/// </summary>
public sealed class MiniComposerNavigatorAndSpeechQueueTests : OpenConnectBunitContext
{
    private static readonly string HighlightPayload = JsonSerializer.Serialize(
        new ComposerNavigatorAction("highlight", "/tasks", "todo-editor"));

    private static IRenderedComponent<CascadingValue<ComposerSession>> RenderComposer(
        BunitContext context,
        ComposerSession session,
        bool startOpen = true)
    {
        context.AddPopoverHost();
        return context.Render<CascadingValue<ComposerSession>>(parameters => parameters
            .Add(p => p.Value, session)
            .AddChildContent<MiniComposer>(composer => composer
                .Add(c => c.StartOpen, startOpen)));
    }

    private static (ComposerSession Session, SessionId SessionId) CreateSession()
    {
        var sessionId = new SessionId(Ulid.NewUlid());
        var session = new ComposerSession();
        session.AttachSession(sessionId.Value.ToString());
        return (session, sessionId);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!predicate())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException($"Condition was not met within {timeoutMs} ms.");
            await Task.Delay(15);
        }
    }

    [Fact]
    public async Task RepeatedIdenticalNavigatorActions_AfterReset_AreAppliedTwice_AndRerenderDoesNotReapply()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddOpenConnectMudServices();
        Services.AddSingleton<IOpenConnectClient>(new SpeechTestClient());
        Services.AddSingleton(new OpenConnectComponentRegistry());

        var applyHandler = JSInterop.SetupVoid("ocComposerNavigator.apply", _ => true).SetVoidResult();
        var (session, sessionId) = CreateSession();
        var cut = RenderComposer(this, session);

        session.ApplyEvent(new EventRecord(sessionId, 1, "navigator.action", HighlightPayload));

        await WaitUntilAsync(() => applyHandler.Invocations.Count == 1);

        // Unrelated event / re-render must not re-apply the same navigator.action.
        session.ApplyEvent(new EventRecord(sessionId, 2, "message.delta", "Working"));
        cut.FindComponent<MiniComposer>().Render();
        await Task.Delay(50);
        Assert.Single(applyHandler.Invocations);

        // Reset via AttachSession and send an identical navigator.action again -> must apply a second time.
        var nextSessionId = new SessionId(Ulid.NewUlid());
        session.AttachSession(nextSessionId.Value.ToString());
        session.ApplyEvent(new EventRecord(nextSessionId, 1, "navigator.action", HighlightPayload));

        await WaitUntilAsync(() => applyHandler.Invocations.Count == 2);
        Assert.Equal(2, applyHandler.Invocations.Count);
    }

    [Fact]
    public async Task RepeatedIdenticalNavigatorActions_WithoutReset_AreAppliedTwice()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddOpenConnectMudServices();
        Services.AddSingleton<IOpenConnectClient>(new SpeechTestClient());
        Services.AddSingleton(new OpenConnectComponentRegistry());

        var applyHandler = JSInterop.SetupVoid("ocComposerNavigator.apply", _ => true).SetVoidResult();
        var (session, sessionId) = CreateSession();
        RenderComposer(this, session);

        session.ApplyEvent(new EventRecord(sessionId, 1, "navigator.action", HighlightPayload));
        await WaitUntilAsync(() => applyHandler.Invocations.Count == 1);

        // A second distinct event with the exact same payload must also be applied.
        session.ApplyEvent(new EventRecord(sessionId, 2, "navigator.action", HighlightPayload));
        await WaitUntilAsync(() => applyHandler.Invocations.Count == 2);
        Assert.Equal(2, applyHandler.Invocations.Count);
    }

    [Fact]
    public async Task NavigatorAction_JsFailure_IsObservedLoggedAndAllowsRetry()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var logger = new CapturingLogger<MiniComposer>();
        var jsRuntime = new FailOnceNavigatorJsRuntime(JSInterop.JSRuntime);
        Services.AddOpenConnectMudServices();
        Services.AddSingleton<IJSRuntime>(jsRuntime);
        Services.AddSingleton<IOpenConnectClient>(new SpeechTestClient());
        Services.AddSingleton(new OpenConnectComponentRegistry());
        Services.AddSingleton<ILogger<MiniComposer>>(logger);

        var (session, sessionId) = CreateSession();
        RenderComposer(this, session);

        session.ApplyEvent(new EventRecord(sessionId, 1, "navigator.action", HighlightPayload));

        await WaitUntilAsync(() => logger.Warnings.Count == 1);
        Assert.Equal(1, jsRuntime.ApplyCalls);

        // Trigger another session notification to retry the pending action -> second attempt succeeds.
        session.ApplyEvent(new EventRecord(sessionId, 2, "message.delta", "Retrying"));

        await WaitUntilAsync(() => jsRuntime.ApplyCalls == 2);

        // Once succeeded, another unrelated event must not re-apply it.
        session.ApplyEvent(new EventRecord(sessionId, 3, "message.delta", "Done"));
        await Task.Delay(50);
        Assert.Equal(2, jsRuntime.ApplyCalls);
    }

    [Fact]
    public async Task SpeechQueue_ConcurrentEnqueueAndDrain_SynthesizesEverySegmentExactlyOnce()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var synthesized = new ConcurrentQueue<string>();
        var client = new SpeechTestClient(async (request, ct) =>
        {
            await Task.Delay(10, ct);
            synthesized.Enqueue(request.Text);
            return new SpeechSynthesisResult("af_heart", "pcm", 24_000, 1, "AAAAAA==");
        });

        Services.AddOpenConnectMudServices();
        Services.AddSingleton<IOpenConnectClient>(client);
        Services.AddSingleton(new OpenConnectComponentRegistry());

        var (session, sessionId) = CreateSession();
        RenderComposer(this, session);

        var sentences = Enumerable.Range(1, 12).Select(i => $"Sentence number {i}.").ToArray();
        var tasks = new List<Task>();
        for (var i = 0; i < sentences.Length; i++)
        {
            var delta = sentences[i] + " ";
            tasks.Add(Task.Run(() =>
            {
                session.ApplyEvent(new EventRecord(sessionId, 0, "message.delta", delta));
            }));
        }

        await Task.WhenAll(tasks);

        // Finalize the streaming response so any trailing segment flushes.
        session.ApplyEvent(new EventRecord(sessionId, 1, "task.completed", "{}"));

        await WaitUntilAsync(() => synthesized.Count >= sentences.Length, timeoutMs: 8000);
        await Task.Delay(100);

        var joined = string.Join(" ", synthesized);
        foreach (var sentence in sentences)
        {
            Assert.Contains(sentence, joined, StringComparison.Ordinal);
        }
        Assert.Equal(synthesized.Count, synthesized.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task SpeechQueue_EnqueueRightAsWorkerFinishesLastItem_DoesNotStrandSegment()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFirstFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var synthesized = new ConcurrentQueue<string>();
        var callCount = 0;

        var client = new SpeechTestClient(async (request, ct) =>
        {
            var index = Interlocked.Increment(ref callCount);
            if (index == 1)
            {
                firstStarted.TrySetResult();
                await allowFirstFinish.Task.WaitAsync(ct);
            }
            synthesized.Enqueue(request.Text);
            return new SpeechSynthesisResult("af_heart", "pcm", 24_000, 1, "AAAAAA==");
        });

        Services.AddOpenConnectMudServices();
        Services.AddSingleton<IOpenConnectClient>(client);
        Services.AddSingleton(new OpenConnectComponentRegistry());

        var (session, sessionId) = CreateSession();
        RenderComposer(this, session);

        session.ApplyEvent(new EventRecord(sessionId, 1, "message.delta", "First segment. "));

        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Release the first segment and immediately enqueue a second segment from another thread
        // to race the worker's empty-queue exit path.
        var release = Task.Run(() => allowFirstFinish.TrySetResult());
        var enqueueSecond = Task.Run(() =>
        {
            session.ApplyEvent(new EventRecord(sessionId, 2, "message.delta", "Second segment."));
        });

        await Task.WhenAll(release, enqueueSecond);
        await WaitUntilAsync(() => synthesized.Count == 2, timeoutMs: 5000);

        Assert.Equal(["First segment.", "Second segment."], synthesized.ToArray());
    }

    [Fact]
    public async Task ToggleSpeechOff_DuringActiveSynthesis_CancelsCleanlyWithoutThrowing()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var synthesisStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var synthesisCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var client = new SpeechTestClient(async (_, ct) =>
        {
            synthesisStarted.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            catch (OperationCanceledException)
            {
                synthesisCancelled.TrySetResult();
                throw;
            }
            return new SpeechSynthesisResult("af_heart", "pcm", 24_000, 1, "AAAAAA==");
        });

        Services.AddOpenConnectMudServices();
        Services.AddSingleton<IOpenConnectClient>(client);
        Services.AddSingleton(new OpenConnectComponentRegistry());

        var (session, sessionId) = CreateSession();
        var cut = RenderComposer(this, session);

        session.ApplyEvent(new EventRecord(sessionId, 1, "message.delta", "Long spoken response."));

        await synthesisStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Toggle speech off while synthesis is actively awaiting the CTS token.
        var voiceOffButton = cut.Find("button.oc-speech-item[title='Turn off voice']");
        await cut.InvokeAsync(() => voiceOffButton.Click());

        await synthesisCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(cut.Find("button.oc-speech-item[title='Listen']"));
    }

    private sealed class FailOnceNavigatorJsRuntime(IJSRuntime inner) : IJSRuntime
    {
        private int _applyCalls;
        public int ApplyCalls => Volatile.Read(ref _applyCalls);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
            => InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            if (string.Equals(identifier, "ocComposerNavigator.apply", StringComparison.Ordinal))
            {
                var attempt = Interlocked.Increment(ref _applyCalls);
                if (attempt == 1)
                    return ValueTask.FromException<TValue>(new JSException("navigator unavailable"));
                return ValueTask.FromResult(default(TValue)!);
            }

            return inner.InvokeAsync<TValue>(identifier, cancellationToken, args);
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public ConcurrentQueue<string> Warnings { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
                Warnings.Enqueue(formatter(state, exception));
        }
    }

    private sealed class SpeechTestClient(
        Func<SpeechSynthesisRequest, CancellationToken, Task<SpeechSynthesisResult>>? synthesize = null)
        : IOpenConnectClient
    {
        public Task<SessionRecord> CreateSessionAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new SessionRecord(
                new SessionId(Ulid.NewUlid()),
                new TenantId(Ulid.NewUlid()),
                new PrincipalId(Ulid.NewUlid()),
                DateTimeOffset.UtcNow));

        public Task<SessionRecord> GetSessionAsync(SessionId sessionId, CancellationToken cancellationToken = default)
            => Task.FromResult(new SessionRecord(
                sessionId,
                new TenantId(Ulid.NewUlid()),
                new PrincipalId(Ulid.NewUlid()),
                DateTimeOffset.UtcNow));

        public Task<TaskRecord> CreateTaskAsync(CreateTaskRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new TaskRecord(
                new TaskId(Ulid.NewUlid()),
                new TenantId(Ulid.NewUlid()),
                new PrincipalId(Ulid.NewUlid()),
                AgentRunState.Accepted));

        public Task<TaskRecord> GetTaskAsync(TaskId taskId, CancellationToken cancellationToken = default)
            => Task.FromResult(new TaskRecord(
                taskId,
                new TenantId(Ulid.NewUlid()),
                new PrincipalId(Ulid.NewUlid()),
                AgentRunState.Completed));

        public Task<TaskRecord> CancelTaskAsync(TaskId taskId, CancellationToken cancellationToken = default)
            => Task.FromResult(new TaskRecord(
                taskId,
                new TenantId(Ulid.NewUlid()),
                new PrincipalId(Ulid.NewUlid()),
                AgentRunState.Cancelled));

        public Task<IReadOnlyList<CapabilityDescriptor>> GetCapabilitiesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<CapabilityDescriptor>>(Array.Empty<CapabilityDescriptor>());

        public Task<SpeechSynthesisResult> SynthesizeSpeechAsync(SpeechSynthesisRequest request, CancellationToken cancellationToken = default)
            => synthesize is not null
                ? synthesize(request, cancellationToken)
                : Task.FromResult(new SpeechSynthesisResult("af_heart", "pcm", 24_000, 1, "AAAAAA=="));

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
}
