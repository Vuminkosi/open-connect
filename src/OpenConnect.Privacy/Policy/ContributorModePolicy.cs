using Microsoft.Extensions.Options;
using OpenConnect.Abstractions;

namespace OpenConnect.Privacy.Policy;

/// <summary>Canonical model and provider identifiers for Contributor-mode external processing.</summary>
public static class ContributorModeModels
{
    /// <summary>Default Meta Contributor-mode reasoning model identifier.</summary>
    public const string DefaultInferenceModelId = "muse-spark-1.3-contributor";

    /// <summary>Default Meta Contributor-mode reasoning HTTPS API base endpoint.</summary>
    public const string DefaultInferenceEndpoint = "https://api.meta.ai/v1";

    /// <summary>Default Meta Contributor-mode transcription model identifier.</summary>
    public const string DefaultTranscriptionModelId = "muse-voice-transcribe-1.0";

    /// <summary>Default Meta Contributor-mode realtime transcription WebSocket endpoint.</summary>
    public const string DefaultTranscriptionRealtimeEndpoint = "wss://api.meta.ai/v1/asr/realtime";

    /// <summary>Default Meta Model API provider identifier.</summary>
    public const string DefaultProviderId = "meta-model-api";

    /// <summary>Determines whether a provider or model targets external Contributor-mode processing.</summary>
    /// <param name="providerId">Configured or requested provider identifier.</param>
    /// <param name="modelId">Configured or requested model identifier.</param>
    /// <returns><see langword="true"/> when the target uses Contributor-mode external processing.</returns>
    public static bool IsContributorModeTarget(string? providerId, string? modelId)
    {
        if (!string.IsNullOrWhiteSpace(modelId))
        {
            var normalizedModel = modelId.Trim();
            if (string.Equals(normalizedModel, DefaultInferenceModelId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(normalizedModel, DefaultTranscriptionModelId, StringComparison.OrdinalIgnoreCase) ||
                normalizedModel.EndsWith("-contributor", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(providerId))
        {
            var normalizedProvider = providerId.Trim();
            if (string.Equals(normalizedProvider, DefaultProviderId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(normalizedProvider, "meta", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(normalizedProvider, "cloud-muse", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>Configures explicit tenant authorization for external Contributor-mode processing.</summary>
public sealed class ContributorModeAuthorizationOptions
{
    /// <summary>
    /// Gets or sets the legacy global setting. Tenant authorization still requires an explicit allow-list entry.
    /// </summary>
    public bool ContributorModeAuthorized { get; set; } = false;

    /// <summary>
    /// Gets the explicit set of tenant identifiers authorized for Contributor-mode external processing.
    /// When non-empty, only tenants present in this set are authorized.
    /// </summary>
    public ISet<string> AuthorizedTenantIds { get; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>Returns whether the specified tenant is explicitly authorized for Contributor-mode processing.</summary>
    /// <param name="tenant">Tenant identifier to check.</param>
    /// <returns><see langword="true"/> if explicitly authorized; otherwise <see langword="false"/>.</returns>
    public bool IsTenantAuthorized(TenantId tenant)
    {
        var tenantValue = tenant.Value.ToString();
        return tenant.Value != default && AuthorizedTenantIds.Contains(tenantValue);
    }
}

/// <summary>Describes a request to use external Contributor-mode inference or transcription.</summary>
/// <param name="Tenant">Tenant requesting external processing.</param>
/// <param name="ProviderId">Target provider identifier.</param>
/// <param name="ModelId">Target model identifier.</param>
/// <param name="PrivacyMode">Active privacy firewall mode.</param>
/// <param name="PrivacyEnabled">Whether privacy enforcement is enabled.</param>
/// <param name="LocalProviderAvailable">Whether an approved local provider is available for fallback.</param>
public sealed record ContributorModeAuthorizationRequest(
    TenantId Tenant,
    string? ProviderId,
    string? ModelId,
    FirewallMode PrivacyMode,
    bool PrivacyEnabled = true,
    bool LocalProviderAvailable = false);

/// <summary>Represents the outcome of evaluating Contributor-mode tenant authorization and privacy mode constraints.</summary>
/// <param name="Allowed">Whether external Contributor-mode processing is permitted.</param>
/// <param name="RequireLocalProvider">Whether the workload must use an approved local provider instead of external egress.</param>
/// <param name="ErrorCode">Stable documented error code when denied, or <see langword="null"/> when allowed.</param>
/// <param name="Reason">Stable machine-readable reason code describing the decision.</param>
public sealed record ContributorModeAuthorizationDecision(
    bool Allowed,
    bool RequireLocalProvider,
    string? ErrorCode,
    string Reason);

/// <summary>Enforces explicit tenant authorization and strict-local/local-only isolation for Contributor-mode processing.</summary>
public interface IContributorModeAuthorizer
{
    /// <summary>Evaluates whether a tenant workload may use external Contributor-mode processing.</summary>
    /// <param name="request">Authorization request context.</param>
    /// <returns>The fail-closed authorization decision.</returns>
    ContributorModeAuthorizationDecision Evaluate(ContributorModeAuthorizationRequest request);
}

/// <summary>Default fail-closed authorizer for Contributor-mode external inference and transcription.</summary>
public sealed class ContributorModeAuthorizer : IContributorModeAuthorizer
{
    private readonly ContributorModeAuthorizationOptions _options;
    private readonly PrivacyOptions? _privacyOptions;

    /// <summary>Creates a Contributor-mode authorizer from configured options.</summary>
    /// <param name="options">Contributor-mode authorization options.</param>
    /// <param name="privacyOptions">Optional host privacy options.</param>
    public ContributorModeAuthorizer(
        IOptions<ContributorModeAuthorizationOptions> options,
        IOptions<PrivacyOptions>? privacyOptions = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value;
        _privacyOptions = privacyOptions?.Value;
    }

    /// <inheritdoc />
    public ContributorModeAuthorizationDecision Evaluate(ContributorModeAuthorizationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var isContributorTarget = ContributorModeModels.IsContributorModeTarget(request.ProviderId, request.ModelId);

        if (request.PrivacyEnabled &&
            (request.PrivacyMode == FirewallMode.LocalOnly || request.PrivacyMode == FirewallMode.StrictLocal))
        {
            if (isContributorTarget)
            {
                if (request.LocalProviderAvailable)
                {
                    var reason = request.PrivacyMode == FirewallMode.LocalOnly
                        ? "local_only_requires_approved_local_provider"
                        : "strict_local_requires_approved_local_provider";
                    return new ContributorModeAuthorizationDecision(
                        Allowed: false,
                        RequireLocalProvider: true,
                        ErrorCode: "remote_egress_forbidden",
                        Reason: reason);
                }

                return new ContributorModeAuthorizationDecision(
                    Allowed: false,
                    RequireLocalProvider: true,
                    ErrorCode: ErrorCodes.PrivacyBlocked,
                    Reason: "remote_egress_forbidden");
            }
        }

        if (!isContributorTarget)
        {
            return new ContributorModeAuthorizationDecision(
                Allowed: true,
                RequireLocalProvider: false,
                ErrorCode: null,
                Reason: "non_contributor_target");
        }

        var authorized = _options.IsTenantAuthorized(request.Tenant);

        if (!authorized)
        {
            return new ContributorModeAuthorizationDecision(
                Allowed: false,
                RequireLocalProvider: false,
                ErrorCode: ErrorCodes.PrivacyBlocked,
                Reason: "contributor_mode_tenant_not_authorized");
        }

        return new ContributorModeAuthorizationDecision(
            Allowed: true,
            RequireLocalProvider: false,
            ErrorCode: null,
            Reason: "contributor_mode_authorized");
    }
}
