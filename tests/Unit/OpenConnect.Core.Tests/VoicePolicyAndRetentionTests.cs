using Microsoft.Extensions.Options;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Speech;
using OpenConnect.Core;
using OpenConnect.Core.Configuration;
using Xunit;

namespace OpenConnect.Core.Tests;

public sealed class VoicePolicyAndRetentionTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void CloudTranscriptionPolicyEvaluator_LocalOnlyAlwaysDeniesUnderEveryApprovalSetting(
        bool requireApproved,
        bool approved)
    {
        var core = new OpenConnectOptions();
        core.Privacy.Enabled = true;
        core.Privacy.Mode = FirewallMode.LocalOnly;

        var cloud = new CloudTranscriptionOptions
        {
            Provider = "cloud-muse",
            Mode = CloudTranscriptionMode.Endpointing,
            RequireApprovedAudioEgress = requireApproved,
            ApprovedAudioEgressPolicy = approved,
            ProviderCapabilitiesVerified = true
        };

        var evaluator = new CloudTranscriptionPolicyEvaluator(Options.Create(cloud), Options.Create(core));
        var decision = evaluator.EvaluateAudioEgress();

        Assert.False(decision.Allowed);
        Assert.Equal(ErrorCodes.VoiceEgressDenied, decision.ErrorCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CloudTranscriptionPolicyEvaluator_StrictLocalDeniesWithoutExplicitApproval(bool requireApproved)
    {
        var core = new OpenConnectOptions();
        core.Privacy.Enabled = true;
        core.Privacy.Mode = FirewallMode.StrictLocal;

        var cloud = new CloudTranscriptionOptions
        {
            Provider = "cloud-muse",
            Mode = CloudTranscriptionMode.Endpointing,
            RequireApprovedAudioEgress = requireApproved,
            ApprovedAudioEgressPolicy = false,
            ProviderCapabilitiesVerified = true
        };

        var evaluator = new CloudTranscriptionPolicyEvaluator(Options.Create(cloud), Options.Create(core));
        var decision = evaluator.EvaluateAudioEgress();

        Assert.False(decision.Allowed);
        Assert.Equal(ErrorCodes.VoiceEgressDenied, decision.ErrorCode);
    }

    [Fact]
    public void CloudTranscriptionPolicyEvaluator_StrictLocalAllowsWithExplicitApprovalAndVerifiedProvider()
    {
        var core = new OpenConnectOptions();
        core.Privacy.Enabled = true;
        core.Privacy.Mode = FirewallMode.StrictLocal;

        var cloud = new CloudTranscriptionOptions
        {
            Provider = "cloud-muse",
            Mode = CloudTranscriptionMode.Endpointing,
            RequireApprovedAudioEgress = true,
            ApprovedAudioEgressPolicy = true,
            ProviderCapabilitiesVerified = true
        };

        var evaluator = new CloudTranscriptionPolicyEvaluator(Options.Create(cloud), Options.Create(core));
        var decision = evaluator.EvaluateAudioEgress();

        Assert.True(decision.Allowed);
        Assert.Null(decision.ErrorCode);
    }

    [Fact]
    public void CloudTranscriptionPolicyEvaluator_DeniesWhenDisabledOrUnverifiedProvider()
    {
        var core = new OpenConnectOptions();
        core.Privacy.Enabled = true;
        core.Privacy.Mode = FirewallMode.PolicyControlled;

        var disabled = new CloudTranscriptionPolicyEvaluator(
            Options.Create(new CloudTranscriptionOptions
            {
                Provider = "cloud-muse",
                Mode = CloudTranscriptionMode.Disabled,
                ApprovedAudioEgressPolicy = true,
                ProviderCapabilitiesVerified = true
            }),
            Options.Create(core));
        var disabledDecision = disabled.EvaluateAudioEgress();
        Assert.False(disabledDecision.Allowed);
        Assert.Equal(ErrorCodes.CapabilityUnavailable, disabledDecision.ErrorCode);

        var unverified = new CloudTranscriptionPolicyEvaluator(
            Options.Create(new CloudTranscriptionOptions
            {
                Provider = "cloud-muse",
                Mode = CloudTranscriptionMode.Endpointing,
                ApprovedAudioEgressPolicy = true,
                ProviderCapabilitiesVerified = false
            }),
            Options.Create(core));
        var unverifiedDecision = unverified.EvaluateAudioEgress();
        Assert.False(unverifiedDecision.Allowed);
        Assert.Equal(ErrorCodes.ProviderUnavailable, unverifiedDecision.ErrorCode);
    }

    [Fact]
    public void DuplexCoordinator_EvictsExpiredClosedSessionsAndBoundsHistoryRetention()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
        var coordinator = new DuplexVoiceSessionCoordinator(
            Options.Create(new OpenConnectVoiceOptions()),
            clock,
            closedSessionRetention: TimeSpan.FromMinutes(5),
            idempotencyRetention: TimeSpan.FromMinutes(5),
            maxAdmittedFinalsPerSession: 3,
            maxProcessedInterruptsPerSession: 2,
            maxRetainedClosedSessions: 4);

        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());

        // Create and close 6 sessions; cap of 4 closed sessions must evict oldest 2 immediately.
        var sessions = new List<SessionId>();
        for (var i = 0; i < 6; i++)
        {
            var sid = new SessionId(Ulid.NewUlid());
            sessions.Add(sid);
            coordinator.OpenSession(tenant, principal, sid, $"vc-{i}");
            coordinator.BeginCapture(tenant, principal, sid, $"cap-{i}", $"vc-{i}");
            var admitted = coordinator.TryAdmitFinal(tenant, principal, sid, $"cap-{i}", 1, $"sensitive transcript {i}");
            Assert.True(admitted.Admitted);
            Assert.Equal($"sensitive transcript {i}", admitted.Transcript);

            // Duplicate check must not retain raw transcript text after admission.
            var dup = coordinator.TryAdmitFinal(tenant, principal, sid, $"cap-{i}", 1, $"sensitive transcript {i}");
            Assert.True(dup.IsDuplicate);
            Assert.Null(dup.Transcript);

            coordinator.FenceConnection(tenant, principal, sid, $"vc-{i}", markReconnecting: false);
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.Equal(4, coordinator.RetainedSessionCount);
        Assert.Null(coordinator.GetSnapshot(tenant, principal, sessions[0]));
        Assert.Null(coordinator.GetSnapshot(tenant, principal, sessions[1]));

        // Advance past closed-session TTL and sweep: all closed sessions must be evicted.
        clock.Advance(TimeSpan.FromMinutes(6));
        var evicted = coordinator.SweepExpiredSessions();
        Assert.Equal(4, evicted);
        Assert.Equal(0, coordinator.RetainedSessionCount);
    }

    private sealed class ManualTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _utcNow = initial;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan delta) => _utcNow += delta;
    }
}
