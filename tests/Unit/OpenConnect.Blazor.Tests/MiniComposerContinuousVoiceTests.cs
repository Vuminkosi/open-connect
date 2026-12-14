using System.Runtime.CompilerServices;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using MudBlazor;
using MudBlazor.Services;
using OpenConnect.Abstractions;
using OpenConnect.Client;
using OpenConnect.Components.Blazor;
using OpenConnect.Components.Contracts;
using Xunit;

namespace OpenConnect.Blazor.Tests;

public sealed class MiniComposerContinuousVoiceTests : OpenConnectBunitContext
{
    public MiniComposerContinuousVoiceTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddOpenConnectMudServices();
        Services.AddSingleton<IKeyInterceptorService, NoopKeyInterceptorService>();
        Services.AddSingleton<IOpenConnectClient>(new StubOpenConnectClient());
        Services.AddSingleton(new OpenConnectComponentRegistry());
    }

    private static ComposerSession CreateAttachedSession()
    {
        var session = new ComposerSession();
        session.AttachSession(Ulid.NewUlid().ToString());
        return session;
    }

    private IRenderedComponent<CascadingValue<ComposerSession>> RenderComposer(
        ComposerSession session,
        bool enableContinuousVoice = false,
        bool? voiceInputAvailable = true,
        Func<string, CancellationToken, Task<string?>>? issueTicket = null)
    {
        JSInterop.SetupVoid("mudPopover.dispose").SetVoidResult();
        JSInterop.Setup<int>("mudpopoverHelper.countProviders").SetResult(1);
        return Render<CascadingValue<ComposerSession>>(parameters => parameters
            .Add(p => p.Value, session)
            .Add(p => p.ChildContent, (RenderFragment)(builder =>
            {
                builder.OpenComponent<MudPopoverProvider>(0);
                builder.CloseComponent();
                builder.OpenComponent<MiniComposer>(1);
                builder.AddAttribute(2, nameof(MiniComposer.StartOpen), true);
                builder.AddAttribute(3, nameof(MiniComposer.EnableContinuousVoice), enableContinuousVoice);
                builder.AddAttribute(4, nameof(MiniComposer.VoiceInputAvailable), voiceInputAvailable);
                builder.AddAttribute(5, nameof(MiniComposer.VoiceConnectionTicketAsync), issueTicket);
                builder.CloseComponent();
            })));
    }

    [Fact]
    public async Task ContinuousVoiceWaitsForAsynchronousTicket()
    {
        var session = CreateAttachedSession();
        var pending = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cut = RenderComposer(session, enableContinuousVoice: true, issueTicket: (id, cancellation) =>
        {
            Assert.Equal(session.SessionId, id);
            return pending.Task;
        });
        var click = cut.Find("button.oc-bubble__live-speak").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => Assert.True(session.IsContinuousVoiceActive));
        Assert.DoesNotContain(JSInterop.Invocations, invocation => invocation.Identifier == "ocComposerVoice.startDuplex");
        pending.SetResult("one-use-ticket");
        await click;
        var invocation = Assert.Single(JSInterop.Invocations, item => item.Identifier == "ocComposerVoice.startDuplex");
        Assert.Contains("one-use-ticket", invocation.Arguments);
    }

    [Fact]
    public void ContinuousVoiceDoesNotStartWhenTicketIssuanceIsDenied()
    {
        var cut = RenderComposer(CreateAttachedSession(), enableContinuousVoice: true,
            issueTicket: (_, _) => Task.FromException<string?>(new UnauthorizedAccessException()));
        cut.Find("button.oc-bubble__live-speak").Click();
        Assert.DoesNotContain(JSInterop.Invocations, invocation => invocation.Identifier == "ocComposerVoice.startDuplex");
        Assert.Contains("unavailable", cut.Markup, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ContinuousVoiceHandlesTicketStoreCapacityExhaustionWithoutBreakingCircuit()
    {
        var store = new OpenConnect.Components.Blazor.Voice.OpenConnectVoiceTicketStore();
        for (var i = 0; i < OpenConnect.Components.Blazor.Voice.OpenConnectVoiceTicketStore.MaxTicketsPerToken; i++)
            store.Issue(Ulid.NewUlid().ToString(), "shared-token");

        var session = CreateAttachedSession();
        var cut = RenderComposer(session, enableContinuousVoice: true,
            issueTicket: (sid, _) => Task.FromResult<string?>(store.Issue(sid, "shared-token")));

        cut.Find("button.oc-bubble__live-speak").Click();

        Assert.DoesNotContain(JSInterop.Invocations, invocation => invocation.Identifier == "ocComposerVoice.startDuplex");
        Assert.False(session.IsContinuousVoiceActive);
        Assert.Contains("unavailable", cut.Markup, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DisposedComposerDoesNotStartVoiceAfterTicketArrives()
    {
        var session = CreateAttachedSession();
        var pending = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ticketCancellation = CancellationToken.None;
        var cut = RenderComposer(session, enableContinuousVoice: true, issueTicket: (_, cancellation) =>
        {
            ticketCancellation = cancellation;
            return pending.Task;
        });
        var click = cut.Find("button.oc-bubble__live-speak").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => Assert.True(session.IsContinuousVoiceActive));
        await cut.FindComponent<MiniComposer>().Instance.DisposeAsync();
        Assert.True(ticketCancellation.IsCancellationRequested);
        pending.SetResult("one-use-ticket");
        await click;
        Assert.DoesNotContain(JSInterop.Invocations, invocation => invocation.Identifier == "ocComposerVoice.startDuplex");
    }

    [Fact]
    public async Task UserCanCancelPendingTicketBeforeVoiceStarts()
    {
        var session = CreateAttachedSession();
        var cancelled = CancellationToken.None;
        var cut = RenderComposer(session, enableContinuousVoice: true, issueTicket: async (_, cancellation) =>
        {
            cancelled = cancellation;
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellation);
            return "unused";
        });
        var start = cut.Find("button.oc-bubble__live-speak").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => Assert.True(session.IsContinuousVoiceActive));
        await cut.Find("button.oc-bubble__live-speak").ClickAsync(new MouseEventArgs());
        await start;
        Assert.True(cancelled.IsCancellationRequested);
        Assert.False(session.IsContinuousVoiceActive);
        Assert.DoesNotContain(JSInterop.Invocations, invocation => invocation.Identifier == "ocComposerVoice.startDuplex");
    }

    [Fact]
    public void ContinuousVoice_DoesNotRenderSeparateLiveVoiceBar()
    {
        var cut = RenderComposer(CreateAttachedSession(), enableContinuousVoice: true);
        Assert.Empty(cut.FindAll(".oc-live-voice-bar"));
    }

    [Fact]
    public async Task ContinuousVoice_UsesExistingVoiceModeControls_AccessibleStatus_AndTransitions()
    {
        var session = CreateAttachedSession();
        var cut = RenderComposer(session, enableContinuousVoice: true);

        var voiceButton = cut.Find("button.oc-bubble__live-speak");
        Assert.Equal("false", voiceButton.GetAttribute("aria-pressed"));
        Assert.Empty(cut.FindAll(".oc-live-voice-bar"));

        // Start continuous voice session via existing Voice mode button
        voiceButton.Click();

        Assert.Contains(JSInterop.Invocations, inv => inv.Identifier == "ocComposerVoice.startDuplex");
        Assert.Equal("true", cut.Find("button.oc-bubble__live-speak").GetAttribute("aria-pressed"));

        var statusLine = cut.Find(".oc-status__line");
        Assert.Equal("polite", statusLine.GetAttribute("aria-live"));
        Assert.Equal("Listening", cut.Find(".oc-status__text").TextContent.Trim());

        var composer = cut.FindComponent<MiniComposer>();

        // Interim partial transcript updates without committing a turn
        await composer.InvokeAsync(() => composer.Instance.OnVoicePartial("Show my tasks", session.SpeechEpoch));
        Assert.Contains("Show my tasks", cut.Find(".oc-bubble__partial-transcript").TextContent);

        // Final transcript commits turn WITHOUT turning off continuous voice
        await composer.InvokeAsync(() => composer.Instance.OnDuplexVoiceFinal("Show my tasks for this week", session.SpeechEpoch));
        Assert.True(session.IsContinuousVoiceActive);
        Assert.Contains(session.Messages, m => m.Role == "user" && m.Text == "Show my tasks for this week");
        Assert.Equal("Thinking…", cut.Find(".oc-status__text").TextContent.Trim());

        // Speaking state enables the header Stop button to interrupt playback
        await composer.InvokeAsync(() => composer.Instance.OnDuplexVoiceStateChanged("speaking", session.SpeechEpoch + 1, null));
        Assert.Equal("Speaking", cut.Find(".oc-status__text").TextContent.Trim());
        var stopSpeakingButton = cut.Find("button[aria-label='Stop speaking']");
        Assert.False(stopSpeakingButton.HasAttribute("disabled"));
        stopSpeakingButton.Click();
        Assert.Contains(JSInterop.Invocations, inv => inv.Identifier == "ocComposerVoice.interruptPlayback");

        // Awaiting confirmation state
        await composer.InvokeAsync(() => composer.Instance.OnDuplexVoiceStateChanged("awaiting_confirmation", session.SpeechEpoch + 1, null));
        Assert.Equal("Awaiting confirmation", cut.Find(".oc-status__text").TextContent.Trim());

        // Existing microphone button mutes / unmutes the continuous session without tearing it down
        cut.Find("button[aria-label='Mute microphone']").Click();
        Assert.Contains(JSInterop.Invocations, inv => inv.Identifier == "ocComposerVoice.setMuted");
        Assert.Equal("Muted", cut.Find(".oc-status__text").TextContent.Trim());
        Assert.True(session.IsContinuousVoiceActive);

        // Toggling the Voice mode button again stops the continuous session
        cut.Find("button.oc-bubble__live-speak").Click();
        Assert.Contains(JSInterop.Invocations, inv => inv.Identifier == "ocComposerVoice.stopSession");
        Assert.False(session.IsContinuousVoiceActive);
    }

    [Fact]
    public void PermissionDenied_ShowsRealReason_AndRetainsTextInput()
    {
        JSInterop.SetupVoid("ocComposerVoice.startDuplex", _ => true)
            .SetException(new JSException("NotAllowedError: Permission denied"));

        var session = CreateAttachedSession();
        var cut = RenderComposer(session, enableContinuousVoice: true);

        cut.Find("button.oc-bubble__live-speak").Click();

        Assert.False(session.IsContinuousVoiceActive);
        Assert.Equal("Unavailable", cut.Find(".oc-status__text").TextContent.Trim());
        Assert.Contains("Microphone permission was denied", cut.Find(".oc-live-voice-error").TextContent);
        // Text input remains enabled and accessible
        Assert.NotEmpty(cut.FindAll(".oc-bubble__input-row input, .oc-bubble__input-row textarea"));
    }

    [Fact]
    public async Task DisposeAsync_StopsActiveContinuousVoiceSessionAndReleasesState()
    {
        var session = CreateAttachedSession();
        var cut = RenderComposer(session, enableContinuousVoice: true);

        cut.Find("button.oc-bubble__live-speak").Click();
        Assert.True(session.IsContinuousVoiceActive);

        var composer = cut.FindComponent<MiniComposer>();
        await composer.Instance.DisposeAsync();

        Assert.Contains(JSInterop.Invocations, inv => inv.Identifier == "ocComposerVoice.stopSession");
        Assert.False(session.IsContinuousVoiceActive);
        Assert.Equal(ComposerMicrophoneState.Off, session.MicrophoneState);
    }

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
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class StubOpenConnectClient : IOpenConnectClient
    {
        public Task<SessionRecord> CreateSessionAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new SessionRecord(new SessionId(Ulid.NewUlid()), new TenantId(Ulid.NewUlid()), new PrincipalId(Ulid.NewUlid()), DateTimeOffset.UtcNow));

        public Task<SessionRecord> GetSessionAsync(SessionId sessionId, CancellationToken cancellationToken = default)
            => Task.FromResult(new SessionRecord(sessionId, new TenantId(Ulid.NewUlid()), new PrincipalId(Ulid.NewUlid()), DateTimeOffset.UtcNow));

        public Task<TaskRecord> CreateTaskAsync(CreateTaskRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new TaskRecord(new TaskId(Ulid.NewUlid()), new TenantId(Ulid.NewUlid()), new PrincipalId(Ulid.NewUlid()), AgentRunState.Accepted));

        public Task<TaskRecord> CancelTaskAsync(TaskId taskId, CancellationToken cancellationToken = default)
            => Task.FromResult(new TaskRecord(taskId, new TenantId(Ulid.NewUlid()), new PrincipalId(Ulid.NewUlid()), AgentRunState.Cancelled));

        public Task<TaskRecord> GetTaskAsync(TaskId taskId, CancellationToken cancellationToken = default)
            => Task.FromResult(new TaskRecord(taskId, new TenantId(Ulid.NewUlid()), new PrincipalId(Ulid.NewUlid()), AgentRunState.Completed));

        public Task<IReadOnlyList<CapabilityDescriptor>> GetCapabilitiesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<CapabilityDescriptor>>(Array.Empty<CapabilityDescriptor>());

        public Task<SpeechSynthesisResult> SynthesizeSpeechAsync(SpeechSynthesisRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new SpeechSynthesisResult("af_heart", "pcm", 24_000, 1, string.Empty));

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
