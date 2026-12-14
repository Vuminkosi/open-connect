using Microsoft.Extensions.Options;
using OpenConnect.Abstractions;
using OpenConnect.Privacy.Gates;
using OpenConnect.Privacy.Policy;
using Xunit;

namespace OpenConnect.Privacy.Tests;

public sealed class ModalityEgressGateTests
{
    private static readonly EgressContext ExternalContext = new(new(Ulid.NewUlid()), new(Ulid.NewUlid()), new(Ulid.NewUlid()), EgressDestination.ExternalModel);
    private static readonly EgressContext LocalContext = new(new(Ulid.NewUlid()), new(Ulid.NewUlid()), new(Ulid.NewUlid()), EgressDestination.Worker);

    [Fact]
    public void RawAudioModalityIsProhibitedFromRemoteEgressUnderStrictLocal()
    {
        var firewall = new PrivacyFirewall(Options.Create(new PrivacyOptions { Enabled = true, Mode = FirewallMode.StrictLocal }), new PolicyEngine());
        var gate = new ModalityEgressGate(firewall);

        var request = new ModalityEgressRequest(ContentModality.Audio, ExternalContext);
        var decision = gate.EvaluateModality(request, FirewallMode.StrictLocal);

        Assert.False(decision.Allowed);
        Assert.Equal("raw_audio_remote_egress_forbidden", decision.Reason);
    }

    [Fact]
    public void UnredactedImageOrDocumentIsProhibitedFromRemoteEgress()
    {
        var firewall = new PrivacyFirewall(Options.Create(new PrivacyOptions { Enabled = true, Mode = FirewallMode.StrictLocal }), new PolicyEngine());
        var gate = new ModalityEgressGate(firewall);

        var request = new ModalityEgressRequest(ContentModality.Image, ExternalContext, HasVerifiedLocalRedaction: false);
        var decision = gate.EvaluateModality(request, FirewallMode.StrictLocal);

        Assert.False(decision.Allowed);
        Assert.Equal("unredacted_media_remote_egress_forbidden", decision.Reason);
    }

    [Theory]
    [InlineData(ContentModality.Image)]
    [InlineData(ContentModality.Document)]
    public void CallerRedactionAssertionDoesNotAuthorizeRemoteMediaEgress(ContentModality modality)
    {
        var firewall = new PrivacyFirewall(Options.Create(new PrivacyOptions { Enabled = true, Mode = FirewallMode.StrictLocal }), new PolicyEngine());
        var gate = new ModalityEgressGate(firewall);

        var request = new ModalityEgressRequest(modality, ExternalContext, HasVerifiedLocalRedaction: true);
        var decision = gate.EvaluateModality(request, FirewallMode.StrictLocal);

        Assert.False(decision.Allowed);
        Assert.Equal("unredacted_media_remote_egress_forbidden", decision.Reason);
    }

    [Fact]
    public void DisabledPrivacyAllowsModalityEgressExplicitly()
    {
        var firewall = new PrivacyFirewall(Options.Create(new PrivacyOptions { Enabled = false, Mode = FirewallMode.Disabled }), new PolicyEngine());
        var gate = new ModalityEgressGate(firewall);

        var request = new ModalityEgressRequest(ContentModality.Audio, ExternalContext);
        var decision = gate.EvaluateModality(request, FirewallMode.Disabled);

        Assert.True(decision.Allowed);
        Assert.Equal("modality_egress_allowed_privacy_disabled", decision.Reason);
    }

    [Theory]
    [InlineData(ContentModality.Text, false)]
    [InlineData(ContentModality.Text, true)]
    [InlineData(ContentModality.Audio, false)]
    [InlineData(ContentModality.Audio, true)]
    [InlineData(ContentModality.Image, false)]
    [InlineData(ContentModality.Image, true)]
    [InlineData(ContentModality.Document, false)]
    [InlineData(ContentModality.Document, true)]
    public void LocalOnlyDeniesExternalDestinationBeforeCheckingVerifiedRedaction(ContentModality modality, bool verifiedRedacted)
    {
        var firewall = new PrivacyFirewall(Options.Create(new PrivacyOptions { Enabled = true, Mode = FirewallMode.LocalOnly }), new PolicyEngine());
        var gate = new ModalityEgressGate(firewall);

        var decision = gate.EvaluateModality(new ModalityEgressRequest(modality, ExternalContext, verifiedRedacted), FirewallMode.LocalOnly);

        Assert.False(decision.Allowed);
        Assert.Equal(SecurityPolicyAction.Block, decision.Action);
        Assert.Equal("remote_egress_forbidden", decision.Reason);
    }

    [Fact]
    public void LocalOnlyDeniesEvaluateRedactedImageForExternalModelAndAllowsWorker()
    {
        var firewall = new PrivacyFirewall(Options.Create(new PrivacyOptions { Enabled = true, Mode = FirewallMode.LocalOnly }), new PolicyEngine());
        var gate = new ModalityEgressGate(firewall);
        var redacted = new Image.ImageRedactionResult(
            Succeeded: true,
            RedactedPngBytes: [137, 80, 78, 71],
            OutputSha256Digest: new string('a', 64),
            Width: 10,
            Height: 10,
            RedactedRegionCount: 1,
            MetadataStripped: true,
            ReasonCode: "redacted");

        var externalDecision = gate.EvaluateRedactedImage(redacted, ExternalContext, FirewallMode.LocalOnly);
        Assert.False(externalDecision.Allowed);
        Assert.Equal("remote_egress_forbidden", externalDecision.Reason);

        var workerDecision = gate.EvaluateRedactedImage(redacted, LocalContext, FirewallMode.LocalOnly);
        Assert.True(workerDecision.Allowed);
        Assert.Equal("modality_egress_allowed", workerDecision.Reason);
    }
}
