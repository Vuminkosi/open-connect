using Microsoft.Extensions.Options;
using OpenConnect.LiveUI;
using Xunit;

namespace OpenConnect.LiveUI.Tests;

public sealed class LiveUIOrchestratorLifetimeTests
{
    [Fact]
    public async Task Orchestrator_ExecutesOver4096SequentialActionsWithBoundedRetention()
    {
        var manifest = new LiveUIManifest(
            LiveUISchema.CurrentVersion,
            "build-1",
            string.Empty,
            [
                new LiveUIRoute(
                    "app.home",
                    "/home",
                    "Home",
                    [
                        new LiveUITarget(
                            "app.save",
                            LiveUITargetKind.Button,
                            "Save",
                            new HashSet<LiveUICapability> { LiveUICapability.Activate },
                            RequiresConfirmation: false)
                    ])
            ]);
        manifest = manifest with { ContentHash = LiveUIManifestHasher.ComputeContentHash(manifest) };

        var orchestrator = new LiveUIOrchestrator(
            new StaticManifestProvider(manifest),
            new AllowAllAuthorizer(),
            new SuccessRuntime(),
            Options.Create(new LiveUIOptions()),
            new LiveUIManifestValidator());

        for (var i = 0; i < 4200; i++)
        {
            var action = new LiveUIAction(
                $"act-{i}",
                LiveUISchema.CurrentVersion,
                "session-long",
                manifest.ContentHash,
                "app.home",
                "app.save",
                LiveUIActionType.Click,
                new LiveUIActionParameters(),
                TimeSpan.FromSeconds(5));

            var receipt = await orchestrator.ExecuteAsync(action);
            Assert.Equal(LiveUIActionOutcome.Completed, receipt.Outcome);
        }

        // Retained completed actions must remain bounded (<= 4096).
        Assert.True(orchestrator.TrackedActionCount <= 4096);

        // Fresh action after 4200 still succeeds, and ClearSession clears retained completed entries.
        var finalReceipt = await orchestrator.ExecuteAsync(new LiveUIAction(
            "act-final",
            LiveUISchema.CurrentVersion,
            "session-long",
            manifest.ContentHash,
            "app.home",
            "app.save",
            LiveUIActionType.Click,
            new LiveUIActionParameters(),
            TimeSpan.FromSeconds(5)));
        Assert.Equal(LiveUIActionOutcome.Completed, finalReceipt.Outcome);
        Assert.True(orchestrator.ClearSession("session-long") > 0);
        Assert.Equal(0, orchestrator.TrackedActionCount);
    }

    private sealed class StaticManifestProvider(LiveUIManifest manifest) : ILiveUIManifestProvider
    {
        public ValueTask<LiveUIManifest?> GetCurrentAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<LiveUIManifest?>(manifest);
    }

    private sealed class AllowAllAuthorizer : ILiveUIActionAuthorizer
    {
        public ValueTask<LiveUIAuthorizationDecision> AuthorizeAsync(LiveUIExecutionContext context, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new LiveUIAuthorizationDecision(true, "allowed", false));
    }

    private sealed class SuccessRuntime : ILiveUIRuntime
    {
        public ValueTask<LiveUIRuntimeResult> ExecuteAsync(LiveUIExecutionContext context, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new LiveUIRuntimeResult(LiveUIActionOutcome.Completed, "ok", true));
    }
}
