using Microsoft.Extensions.Options;
using OpenConnect.Abstractions;
using OpenConnect.Privacy;
using OpenConnect.Privacy.Policy;

namespace OpenConnect.Docs.Cloud;

public sealed record CloudInferencePrivacyMessage(string Role, string Content);
public sealed record CloudInferencePrivacyRequest(CloudInferencePrivacyMessage[] Messages, string? ModelId = null);

public interface ICloudInferencePrivacyEvidenceStore
{
    Task AppendAsync(CloudCredentialIdentity identity, Guid requestId, string fingerprintKeyId, byte[] fingerprint, string outcome, string traceId, CancellationToken cancellationToken);
}

// Cloud inspection is independent of the calling application's own privacy firewall.
public sealed class CloudInferencePrivacyService(ISecurityDetector? detector)
{
    private readonly PrivacyFirewall _firewall = new(Options.Create(new PrivacyOptions()), new PolicyEngine(detector));

    public Task<CloudPrivacyDecision> EvaluateAsync(CloudCredentialIdentity identity, Guid requestId, IReadOnlyList<CloudInferencePrivacyMessage> messages, CancellationToken cancellationToken) =>
        EvaluateAsync(identity, requestId, messages, EgressDestination.Worker, cancellationToken);

    public Task<CloudPrivacyDecision> EvaluateExternalAsync(CloudCredentialIdentity identity, Guid requestId, IReadOnlyList<CloudInferencePrivacyMessage> messages, CancellationToken cancellationToken) =>
        EvaluateAsync(identity, requestId, messages, EgressDestination.ExternalModel, cancellationToken);

    private async Task<CloudPrivacyDecision> EvaluateAsync(CloudCredentialIdentity identity, Guid requestId, IReadOnlyList<CloudInferencePrivacyMessage> messages,
        EgressDestination destination, CancellationToken cancellationToken)
    {
        if (identity.TenantId == Guid.Empty || identity.ApplicationId == Guid.Empty || requestId == Guid.Empty || messages is null || messages.Count is < 1 or > 64 ||
            messages.Any(x => x is null || x.Role is not ("system" or "user" or "assistant" or "tool") || x.Content is null || x.Content.Length > 32768) ||
            messages.Sum(x => (long)x.Content.Length) is < 1 or > 65536)
            return new(false, "invalid_request");
        try
        {
            if (!_firewall.Enabled)
                return new(false, "detector_unavailable");
            var context = new EgressContext(new TenantId(ToUlid(identity.TenantId)), new PrincipalId(ToUlid(identity.ApplicationId)),
                new SessionId(ToUlid(requestId)), destination);
            // Check individual messages and the unseparated sequence to catch sensitive values split between messages.
            foreach (var content in messages.Select(x => x.Content).Append(string.Concat(messages.Select(x => x.Content))))
            {
                if (content.Length == 0)
                    continue;
                var decision = await _firewall.EvaluateAsync(content, context, cancellationToken);
                if (!decision.Allowed || decision.DetectedEntities is null || decision.SanitizedContent is null)
                    return new(false, "detector_unavailable");
                if (decision.DetectedEntities.Count != 0 || !string.Equals(content, decision.SanitizedContent, StringComparison.Ordinal))
                    return new(false, "privacy_blocked");
            }
            return new(true, "allowed");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { return new(false, "detector_unavailable"); }
    }

    private static Ulid ToUlid(Guid value)
    {
        UInt128 number = 0;
        foreach (var b in value.ToByteArray(bigEndian: true))
            number = (number << 8) | b;
        Span<char> encoded = stackalloc char[26];
        const string alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
        for (var i = encoded.Length - 1; i >= 0; i--)
        { encoded[i] = alphabet[(int)(number & 31)]; number >>= 5; }
        return Ulid.Parse(new string(encoded));
    }
}
