using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenConnect.Abstractions;
using OpenConnect.Core;
using OpenConnect.Core.Configuration;
using OpenConnect.Privacy.Policy;

namespace OpenConnect.Hosting.AspNetCore.Voice;

internal readonly record struct VoiceAudioEgressDecision(
    bool LiveTranscriptionAllowed,
    bool ExternalAudioAllowed,
    string? ErrorCode,
    string Reason);

/// <summary>Single host-owned audio-egress privacy decision shared by v1 and v2 voice WebSocket handlers.</summary>
internal static class VoiceAudioEgressPolicy
{
    public static VoiceAudioEgressDecision Evaluate(IServiceProvider services) =>
        Evaluate(services, tenantId: null);

    public static VoiceAudioEgressDecision Evaluate(IServiceProvider services, TenantId? tenantId)
    {
        ArgumentNullException.ThrowIfNull(services);

        var voiceOptions = services.GetService<IOptions<OpenConnectVoiceOptions>>()?.Value;
        if (voiceOptions is { EnableLiveTranscription: false })
        {
            return new VoiceAudioEgressDecision(
                LiveTranscriptionAllowed: false,
                ExternalAudioAllowed: false,
                ErrorCode: ErrorCodes.CapabilityUnavailable,
                Reason: "Live transcription is disabled.");
        }

        var configuration = services.GetService<IConfiguration>();
        if (configuration?.GetValue<bool>("Workers:Transcription:RealtimeLocalOnly") ?? false)
        {
            return new VoiceAudioEgressDecision(
                LiveTranscriptionAllowed: true,
                ExternalAudioAllowed: false,
                ErrorCode: ErrorCodes.VoiceEgressDenied,
                Reason: "Transcription worker is configured for local-only mode.");
        }

        var cloudOptions = services.GetService<IOptions<CloudTranscriptionOptions>>()?.Value;
        var approvedRawAudioEgress = cloudOptions is { ApprovedAudioEgressPolicy: true };

        // Enforce LocalOnly before any approval flag across all registered privacy option sources.
        var hostPrivacy = services.GetService<IOptions<OpenConnect.Privacy.PrivacyOptions>>()?.Value;
        var corePrivacy = services.GetService<IOptions<OpenConnect.Core.Configuration.PrivacyOptions>>()?.Value;
        var coreOptions = services.GetService<IOptions<OpenConnectOptions>>()?.Value;

        if (IsLocalOnly(hostPrivacy) || IsLocalOnly(corePrivacy) || IsLocalOnly(coreOptions?.Privacy))
        {
            return new VoiceAudioEgressDecision(
                LiveTranscriptionAllowed: true,
                ExternalAudioAllowed: false,
                ErrorCode: ErrorCodes.VoiceEgressDenied,
                Reason: "LocalOnly privacy mode prohibits external audio egress under every approval setting.");
        }

        var providerId = FirstNonEmpty(
            cloudOptions?.Provider,
            configuration?["Workers:Transcription:Provider"]);
        var modelId = FirstNonEmpty(
            configuration?["OpenConnect:ASR_MODEL"],
            configuration?["OpenConnect:TranscriptionModel"],
            configuration?["OpenConnect:VoiceModel"],
            configuration?["Workers:Transcription:ModelId"]);
        var isContributorTarget = ContributorModeModels.IsContributorModeTarget(providerId, modelId);

        var isStrictLocal = IsStrictLocal(hostPrivacy) || IsStrictLocal(corePrivacy) || IsStrictLocal(coreOptions?.Privacy);
        if (isStrictLocal)
        {
            if (isContributorTarget)
            {
                // StrictLocal workloads must use an approved local provider or fail closed — never falling back to external Contributor mode.
                return new VoiceAudioEgressDecision(
                    LiveTranscriptionAllowed: true,
                    ExternalAudioAllowed: false,
                    ErrorCode: ErrorCodes.PrivacyBlocked,
                    Reason: "StrictLocal privacy mode prohibits external Contributor-mode audio egress; use an approved local provider or fail closed.");
            }

            if (!approvedRawAudioEgress)
            {
                return new VoiceAudioEgressDecision(
                    LiveTranscriptionAllowed: true,
                    ExternalAudioAllowed: false,
                    ErrorCode: ErrorCodes.VoiceEgressDenied,
                    Reason: "StrictLocal privacy mode prohibits external raw-audio egress without explicit approved audio egress policy.");
            }
        }
        else if (IsPolicyControlled(hostPrivacy) || IsPolicyControlled(corePrivacy) || IsPolicyControlled(coreOptions?.Privacy))
        {
            if (cloudOptions is { RequireApprovedAudioEgress: true, ApprovedAudioEgressPolicy: false })
            {
                return new VoiceAudioEgressDecision(
                    LiveTranscriptionAllowed: true,
                    ExternalAudioAllowed: false,
                    ErrorCode: ErrorCodes.VoiceEgressDenied,
                    Reason: "Privacy policy requires explicit approved audio egress policy for external audio.");
            }
        }

        if (isContributorTarget)
        {
            var effectiveMode = ResolveEffectiveFirewallMode(hostPrivacy, corePrivacy, coreOptions?.Privacy, out var privacyEnabled);
            var contributorAuthorizer = services.GetService<IContributorModeAuthorizer>();
            if (contributorAuthorizer is not null)
            {
                var decision = contributorAuthorizer.Evaluate(new ContributorModeAuthorizationRequest(
                    Tenant: tenantId ?? default,
                    ProviderId: providerId,
                    ModelId: modelId,
                    PrivacyMode: effectiveMode,
                    PrivacyEnabled: privacyEnabled,
                    LocalProviderAvailable: false));
                if (!decision.Allowed)
                {
                    return new VoiceAudioEgressDecision(
                        LiveTranscriptionAllowed: true,
                        ExternalAudioAllowed: false,
                        ErrorCode: decision.ErrorCode ?? ErrorCodes.PrivacyBlocked,
                        Reason: decision.Reason);
                }
            }
            else
            {
                var contributorOptions = services.GetService<IOptions<ContributorModeAuthorizationOptions>>()?.Value;
                var authorized = contributorOptions?.IsTenantAuthorized(tenantId ?? default) == true;

                if (!authorized)
                {
                    return new VoiceAudioEgressDecision(
                        LiveTranscriptionAllowed: true,
                        ExternalAudioAllowed: false,
                        ErrorCode: ErrorCodes.PrivacyBlocked,
                        Reason: "Contributor-mode external transcription requires explicit tenant authorization.");
                }
            }
        }

        var registeredEvaluator = services.GetService<CloudTranscriptionPolicyEvaluator>();
        if (registeredEvaluator is not null)
        {
            var evalDecision = registeredEvaluator.EvaluateAudioEgress();
            if (!evalDecision.Allowed)
            {
                return new VoiceAudioEgressDecision(
                    LiveTranscriptionAllowed: true,
                    ExternalAudioAllowed: false,
                    ErrorCode: evalDecision.ErrorCode ?? ErrorCodes.VoiceEgressDenied,
                    Reason: evalDecision.Reason);
            }
        }
        else if (cloudOptions is not null)
        {
            if (cloudOptions.Mode == CloudTranscriptionMode.Disabled)
            {
                return new VoiceAudioEgressDecision(
                    LiveTranscriptionAllowed: true,
                    ExternalAudioAllowed: false,
                    ErrorCode: ErrorCodes.CapabilityUnavailable,
                    Reason: "Cloud transcription is disabled.");
            }

            if (string.IsNullOrWhiteSpace(cloudOptions.Provider) || !cloudOptions.ProviderCapabilitiesVerified)
            {
                return new VoiceAudioEgressDecision(
                    LiveTranscriptionAllowed: true,
                    ExternalAudioAllowed: false,
                    ErrorCode: ErrorCodes.ProviderUnavailable,
                    Reason: "Cloud transcription provider capabilities have not been verified.");
            }
        }

        return new VoiceAudioEgressDecision(
            LiveTranscriptionAllowed: true,
            ExternalAudioAllowed: true,
            ErrorCode: null,
            Reason: "approved");
    }

    private static string? FirstNonEmpty(params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                return candidate.Trim();
            }
        }

        return null;
    }

    private static FirewallMode ResolveEffectiveFirewallMode(
        OpenConnect.Privacy.PrivacyOptions? hostPrivacy,
        OpenConnect.Core.Configuration.PrivacyOptions? corePrivacy,
        OpenConnect.Core.Configuration.PrivacyOptions? coreOptionsPrivacy,
        out bool privacyEnabled)
    {
        if (hostPrivacy is { Enabled: true })
        {
            privacyEnabled = true;
            return hostPrivacy.Mode;
        }

        if (corePrivacy is { Enabled: true })
        {
            privacyEnabled = true;
            return corePrivacy.Mode;
        }

        if (coreOptionsPrivacy is { Enabled: true })
        {
            privacyEnabled = true;
            return coreOptionsPrivacy.Mode;
        }

        privacyEnabled = false;
        return FirewallMode.Disabled;
    }

    private static bool IsLocalOnly(OpenConnect.Privacy.PrivacyOptions? options) =>
        options is { Enabled: true, Mode: FirewallMode.LocalOnly };

    private static bool IsLocalOnly(OpenConnect.Core.Configuration.PrivacyOptions? options) =>
        options is { Enabled: true, Mode: FirewallMode.LocalOnly };

    private static bool IsStrictLocal(OpenConnect.Privacy.PrivacyOptions? options) =>
        options is { Enabled: true, Mode: FirewallMode.StrictLocal };

    private static bool IsStrictLocal(OpenConnect.Core.Configuration.PrivacyOptions? options) =>
        options is { Enabled: true, Mode: FirewallMode.StrictLocal };

    private static bool IsPolicyControlled(OpenConnect.Privacy.PrivacyOptions? options) =>
        options is { Enabled: true, Mode: FirewallMode.PolicyControlled };

    private static bool IsPolicyControlled(OpenConnect.Core.Configuration.PrivacyOptions? options) =>
        options is { Enabled: true, Mode: FirewallMode.PolicyControlled };
}
