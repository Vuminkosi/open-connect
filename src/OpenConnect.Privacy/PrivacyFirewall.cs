using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using OpenConnect.Abstractions;
using OpenConnect.Privacy.Gates;
using OpenConnect.Privacy.Policy;
using OpenConnect.Privacy.Restoration;
using OpenConnect.Privacy.Rules;
using OpenConnect.Privacy.Tokenization;

namespace OpenConnect.Privacy;

/// <summary>Applies configured privacy options when evaluating content for egress.</summary>
public sealed class PrivacyFirewall : IPrivacyFirewall
{
    private readonly PrivacyOptions _options;
    private readonly PolicyEngine _policyEngine;

    /// <summary>Creates a firewall using the configured options and policy engine.</summary>
    /// <param name="options">Privacy configuration.</param>
    /// <param name="policyEngine">Engine used to evaluate content.</param>
    /// <exception cref="ArgumentOutOfRangeException">The configured default token lifetime is not positive.</exception>
    public PrivacyFirewall(IOptions<PrivacyOptions> options, PolicyEngine policyEngine)
    {
        _options = options.Value;
        _policyEngine = policyEngine;
        if (_options.DefaultTokenTtl <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "Token TTL must be positive.");
        if (_options.MaxVaultEntries <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "Maximum vault entries must be positive.");
    }

    /// <inheritdoc />
    public bool Enabled => _options.Enabled && _options.Mode != FirewallMode.Disabled;

    /// <inheritdoc />
    public ValueTask<EgressDecision> EvaluateAsync(string content, EgressContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        if (!_options.Enabled || _options.Mode == FirewallMode.Disabled)
            return ValueTask.FromResult(new EgressDecision(true, content, Array.Empty<EntitySpan>(), SecurityPolicyAction.Allow, "privacy_enforcement_disabled"));

        if (context.Destination == EgressDestination.Output)
        {
            if (_options.Mode == FirewallMode.LocalOnly)
                return ValueTask.FromResult(new EgressDecision(false, null, Array.Empty<EntitySpan>(), SecurityPolicyAction.Block, "remote_egress_forbidden"));
            if (!_options.EnableOutputInspection)
                return ValueTask.FromResult(new EgressDecision(true, content, Array.Empty<EntitySpan>(), SecurityPolicyAction.Allow, "output_inspection_disabled"));
            return _policyEngine.EvaluateAsync(content, context, _options.Mode, _options.Enabled, cancellationToken);
        }

        if (_options.Mode == FirewallMode.LocalOnly && context.Destination != EgressDestination.Worker)
            return ValueTask.FromResult(new EgressDecision(false, null, Array.Empty<EntitySpan>(), SecurityPolicyAction.Block, "remote_egress_forbidden"));

        if (!_options.RequireEgressValidation)
            return ValueTask.FromResult(new EgressDecision(true, content, Array.Empty<EntitySpan>(), SecurityPolicyAction.Allow, "egress_validation_disabled"));

        return _policyEngine.EvaluateAsync(content, context, _options.Mode, _options.Enabled, cancellationToken);
    }
}

/// <summary>Registers and configures the single host privacy firewall without duplicating instances.</summary>
public static class PrivacyServiceCollectionExtensions
{
    /// <summary>Ensures the single host privacy firewall, policy engine, egress gate, and encrypted token vault are registered.</summary>
    public static IServiceCollection EnsureHostPrivacyServices(
        this IServiceCollection services,
        Action<PrivacyOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddOptions<PrivacyOptions>();
        if (configure is not null)
            services.Configure(configure);
        services.AddOptions<ContributorModeAuthorizationOptions>();

        services.TryAddSingleton<ITokenVault>(sp =>
        {
            var options = sp.GetService<IOptions<PrivacyOptions>>()?.Value ?? new PrivacyOptions();
            return new TokenVault(RandomNumberGenerator.GetBytes(32), sp.GetService<TimeProvider>(), options.MaxVaultEntries, sweepInterval: null);
        });
        services.TryAddSingleton<TokenGenerator>();
        services.TryAddSingleton<PolicyEngine>(sp => new PolicyEngine(sp.GetService<ISecurityDetector>()));
        services.TryAddSingleton<IContributorModeAuthorizer, ContributorModeAuthorizer>();
        services.TryAddSingleton<IPrivacyFirewall, PrivacyFirewall>();
        services.TryAddSingleton<IEgressGate, EgressGate>();
        services.TryAddSingleton<ITokenRestorationService, TokenRestorationService>();
        services.TryAddSingleton<OutgoingContentScanner>();
        services.TryAddSingleton<ModalityEgressGate>();
        services.TryAddSingleton<Image.HostImageRedactor>();
        services.TryAddSingleton<ISecurityEvidenceSink, InMemorySecurityEvidenceSink>();
        return services;
    }

    /// <summary>Registers the deterministic local rules detector for PII, secrets, and checksums.</summary>
    public static IServiceCollection AddOpenConnectRulesDetector(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<ISecurityDetector>(sp =>
        {
            var options = sp.GetService<IOptions<PrivacyOptions>>()?.Value ?? new PrivacyOptions();
            return new RulesSecurityDetector(
                options.EnableTokenization ? sp.GetService<ITokenVault>() : null,
                customRules: null,
                tokenTtl: options.DefaultTokenTtl);
        });
        return services;
    }

    /// <summary>
    /// Internal bridge invoked by <c>OpenConnect.Core.ServiceCollectionExtensions.AddOpenConnectSecurityWorker</c>
    /// to wire the authenticated worker client, <see cref="Worker.SecurityWorkerDetector"/>, bounded redactor,
    /// and fail-closed required-coverage enforcement regardless of registration order.
    /// </summary>
    internal static IServiceCollection EnsureSecurityWorkerEnforcement(
        IServiceCollection services,
        Uri? endpoint,
        bool requireAuthenticatedTransport,
        bool allowInsecureLoopbackHttpInDevelopment,
        string? bearerToken,
        int maxTextBytes,
        int maxImageBytes,
        int maxFileBytes,
        int maxResponseBytes,
        int maxConcurrentRequests,
        TimeSpan requestTimeout,
        int redactorMaxImageBytes,
        int redactorMaxMegapixels,
        int redactorPaddingPixels,
        IReadOnlyList<string> textDetectors,
        IReadOnlySet<string> requiredTextDetectors,
        bool hasMissingRequiredCoverage)
    {
        ArgumentNullException.ThrowIfNull(services);
        EnsureHostPrivacyServices(services, configure: null);

        if (redactorMaxImageBytes > 0 && redactorMaxMegapixels > 0 && redactorPaddingPixels >= 0)
        {
            services.Replace(ServiceDescriptor.Singleton(
                new Image.HostImageRedactor(redactorMaxImageBytes, redactorMaxMegapixels, redactorPaddingPixels)));
        }

        if (endpoint is not null)
        {
            services.TryAddSingleton<ISecurityWorkerClient>(_ => new Worker.HttpSecurityWorkerClient(
                new Worker.SecurityWorkerClientOptions
                {
                    Endpoint = endpoint,
                    RequireAuthenticatedTransport = requireAuthenticatedTransport,
                    AllowInsecureLoopbackHttpInDevelopment = allowInsecureLoopbackHttpInDevelopment,
                    BearerToken = bearerToken,
                    MaxTextBytes = maxTextBytes,
                    MaxImageBytes = maxImageBytes,
                    MaxFileBytes = maxFileBytes,
                    MaxResponseBytes = maxResponseBytes,
                    MaxConcurrentRequests = maxConcurrentRequests,
                    RequestTimeout = requestTimeout
                }));
        }

        if (hasMissingRequiredCoverage)
        {
            services.Replace(ServiceDescriptor.Singleton<ISecurityDetector>(FailClosedUnavailableSecurityDetector.Instance));
            return services;
        }

        var requiresWorkerDetector =
            endpoint is not null ||
            requiredTextDetectors.Any(d => !string.Equals(d, "rules", StringComparison.Ordinal)) ||
            textDetectors.Any(d => !string.Equals(d, "rules", StringComparison.Ordinal)) ||
            services.Any(d => d.ServiceType == typeof(ISecurityWorkerClient));

        if (textDetectors.Count > 0 && requiresWorkerDetector)
        {
            var detectorList = textDetectors.ToArray();
            var requiredSet = new HashSet<string>(requiredTextDetectors, StringComparer.Ordinal);
            services.Replace(ServiceDescriptor.Singleton<ISecurityDetector>(sp =>
            {
                var client = sp.GetService<ISecurityWorkerClient>();
                if (client is null)
                    return FailClosedUnavailableSecurityDetector.Instance;
                var privacyOptions = sp.GetService<IOptions<PrivacyOptions>>()?.Value ?? new PrivacyOptions();
                return new Worker.SecurityWorkerDetector(
                    client,
                    detectorList,
                    requiredSet,
                    vault: privacyOptions.EnableTokenization ? sp.GetService<ITokenVault>() : null);
            }));
        }
        else if (textDetectors.Count > 0)
        {
            services.TryAddSingleton<ISecurityDetector>(sp =>
            {
                var privacyOptions = sp.GetService<IOptions<PrivacyOptions>>()?.Value ?? new PrivacyOptions();
                return new RulesSecurityDetector(
                    privacyOptions.EnableTokenization ? sp.GetService<ITokenVault>() : null,
                    customRules: null,
                    tokenTtl: privacyOptions.DefaultTokenTtl);
            });
        }

        return services;
    }

    private sealed class FailClosedUnavailableSecurityDetector : ISecurityDetector
    {
        public static FailClosedUnavailableSecurityDetector Instance { get; } = new();

        public ValueTask<DetectorResult> DetectAndSanitizeAsync(
            string content,
            EgressContext context,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new DetectorResult(false, string.Empty, Array.Empty<EntitySpan>()));
    }
}
