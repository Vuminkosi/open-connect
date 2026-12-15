using OpenConnect.Abstractions;

namespace OpenConnect.Core.Configuration;

public sealed class OpenConnectOptions
{
    public const string SectionName = "OpenConnect";
    /// <summary>Transport configuration.</summary>
    public TransportOptions Transport { get; } = new();
    /// <summary>Runtime configuration.</summary>
    public RuntimeOptions Runtime { get; } = new();
    public AgentRegistryOptions Agents { get; } = new();
    public PrivacyOptions Privacy { get; } = new();
}

/// <summary>Configures the message transport.</summary>
public sealed class TransportOptions
{
    /// <summary>Gets or sets the transport mode.</summary>
    public OpenConnectTransportMode Mode { get; set; } = OpenConnectTransportMode.InMemoryDevelopment;
}

/// <summary>Configures shared runtime resources.</summary>
public sealed class RuntimeOptions
{
    /// <summary>Gets or sets the optional instructions file path.</summary>
    public string? InstructionsPath { get; set; }
}

public sealed class AgentRegistryOptions
{
    public AgentExecutionMode DefaultExecutionMode { get; set; } = AgentExecutionMode.Interactive;
    public bool RegisterLeadAgent { get; set; } = true;
    /// <summary>Gets or sets the execution identity mode.</summary>
    public AgentIdentityMode IdentityMode { get; set; } = AgentIdentityMode.ActiveUser;
    public int MaxDelegationDepth { get; set; } = 2;
    public int MaxConcurrentSubagents { get; set; } = 3;
    public int MaxTotalSubagentsPerRun { get; set; } = 8;
    public int MaxTotalToolCalls { get; set; } = 20;
    public int MaxModelCalls { get; set; } = 12;
    /// <summary>Gets or sets the maximum token usage per run, measured as the ledger UTF-8 byte-count estimate. <see cref="long.MaxValue"/> means unlimited.</summary>
    public long MaxTokens { get; set; } = long.MaxValue;
    public int MaxQueuedAgents { get; set; } = int.MaxValue;
    public long MaxCostMicrocents { get; set; } = long.MaxValue;
    /// <summary>Gets or sets the metered cost rate in microcents per thousand tokens applied to
    /// model-call token estimates as <c>ceil(tokens * rate / 1000)</c>. Zero (the default) meters
    /// zero cost, so the cost dimension never denies on its own until a nonzero rate is configured.</summary>
    public long MicrocentsPerThousandTokens { get; set; } = 0;
    public TimeSpan MaxTurnDuration { get; set; } = TimeSpan.FromSeconds(120);
    public TimeSpan MaxToolDuration { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan LongRunningThreshold { get; set; } = TimeSpan.FromSeconds(3);
    public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(10);
    public TimeSpan ProgressCoalescingInterval { get; set; } = TimeSpan.FromSeconds(1);
    public AgentOrchestrationMode OrchestrationMode { get; set; } = AgentOrchestrationMode.Direct;
    public AgentContextSharingMode ContextSharing { get; set; } = AgentContextSharingMode.TaskSummary;
    public AgentHistoryPolicy SessionHistory { get; set; } = AgentHistoryPolicy.RecentTurns;
    public AgentMemoryMode MemoryMode { get; set; } = AgentMemoryMode.SessionOnly;
    public SessionTurnConcurrency Concurrency { get; set; } = SessionTurnConcurrency.Serialize;
}

/// <summary>Configures privacy firewall enforcement, detectors, and security policies.</summary>
public sealed class PrivacyOptions
{
    /// <summary>Gets or sets whether privacy enforcement is enabled. Defaults to <see langword="true"/>.</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>
    /// Gets or sets the firewall enforcement mode.
    /// <see cref="FirewallMode.StrictLocal"/> runs local detection and sanitizes external egress;
    /// <see cref="FirewallMode.LocalOnly"/> blocks non-worker destinations;
    /// <see cref="FirewallMode.PolicyControlled"/> applies local text detection and sanitization like <see cref="FirewallMode.StrictLocal"/> while permitting explicit tenant-authorized policies such as Contributor-mode media egress;
    /// <see cref="FirewallMode.Disabled"/> disables firewall enforcement.
    /// </summary>
    public FirewallMode Mode { get; set; } = FirewallMode.StrictLocal;
    /// <summary>
    /// Gets or sets the configured failure action when a required detector is unavailable or fails.
    /// The host privacy policy engine currently always fails closed (<see cref="FirewallFailureAction.Deny"/>);
    /// <see cref="FirewallFailureAction.LocalOnlyIfVerified"/> is validated and reserved for future local-model fallback routing and currently fails closed identically to <see cref="FirewallFailureAction.Deny"/>.
    /// </summary>
    public FirewallFailureAction OnFailure { get; set; } = FirewallFailureAction.Deny;
    /// <summary>Gets or sets whether outbound egress validation (non-output destinations) is enforced. Defaults to <see langword="true"/>.</summary>
    public bool RequireEgressValidation { get; set; } = true;
    /// <summary>Gets or sets whether detected spans are tokenized through the host token vault (when <see langword="true"/>) or redacted with static placeholders (when <see langword="false"/>). Defaults to <see langword="true"/>.</summary>
    public bool EnableTokenization { get; set; } = true;
    /// <summary>Gets or sets whether content targeting <c>Output</c> (such as guarded model responses and streaming updates) is inspected before emission. Defaults to <see langword="true"/>.</summary>
    public bool EnableOutputInspection { get; set; } = true;
    public DetectorOptions Rules { get; } = new() { Enabled = true };
    public DetectorOptions GlinerPii { get; } = new();
    public DetectorOptions Gliner => GlinerPii;
    public DetectorOptions DebertaInjection { get; } = new();
    public DetectorOptions Deberta => DebertaInjection;
    public DetectorOptions Qwen3Guard { get; } = new();
    public DetectorOptions PaddleOcr { get; } = new();
    public DetectorOptions YuNet { get; } = new();
    public DetectorOptions Malware { get; } = new();
    public SecurityAgentToolsOptions AgentTools { get; } = new();
    public SecurityPromptInjectionOptions PromptInjection { get; } = new();
    public SecurityImageRedactionOptions ImageRedaction { get; } = new();
    public SecurityTransportLimitsOptions Limits { get; } = new();
    public ISet<SecurityCoverage> RequiredCoverage { get; } = new HashSet<SecurityCoverage>();
    /// <summary>Gets the security coverage policies.</summary>
    public SecurityPolicyOptions Policies { get; } = new();
}

/// <summary>Actions to apply when security coverage detects a condition.</summary>
public sealed class SecurityPolicyOptions
{
    /// <summary>Gets the action for structured PII.</summary>
    public SecurityPolicyAction StructuredPii { get; set; } = SecurityPolicyAction.Mask;
    /// <summary>Gets the optional action for semantic PII.</summary>
    public SecurityPolicyAction? SemanticPii { get; set; }
    /// <summary>Gets the optional action for prompt injection.</summary>
    public SecurityPolicyAction? PromptInjection { get; set; }
    /// <summary>Gets the optional action for content safety.</summary>
    public SecurityPolicyAction? ContentSafety { get; set; }
    /// <summary>Gets the optional action for image text.</summary>
    public SecurityPolicyAction? ImageText { get; set; }
    /// <summary>Gets the optional action for face detection.</summary>
    public SecurityPolicyAction? FaceDetection { get; set; }
    /// <summary>Gets the optional action for malware detection.</summary>
    public SecurityPolicyAction? Malware { get; set; }
    /// <summary>Gets or sets the action when required coverage is unavailable.</summary>
    public SecurityCoverageUnavailableAction UnsupportedRequiredCoverage { get; set; } = SecurityCoverageUnavailableAction.Block;
}

/// <summary>Configures authorized security tools exposed to agents via ToolBroker.</summary>
public sealed class SecurityAgentToolsOptions
{
    public bool Enabled { get; set; } = false;
    public ISet<string> AllowedToolIds { get; } = new HashSet<string>(StringComparer.Ordinal);
}

/// <summary>Configures host prompt-injection enforcement thresholds and actions.</summary>
public sealed class SecurityPromptInjectionOptions
{
    public bool Enabled { get; set; } = false;
    public double Threshold { get; set; } = 0.80;
    public SecurityPolicyAction Action { get; set; } = SecurityPolicyAction.Block;
    public bool MarkUntrustedContent { get; set; } = true;
}

/// <summary>Configures host-owned flattened raster image redaction.</summary>
public sealed class SecurityImageRedactionOptions
{
    public bool Enabled { get; set; } = false;
    public int RegionPaddingPixels { get; set; } = 4;
    public bool StripMetadata { get; set; } = true;
    public bool RecheckRedactedOutput { get; set; } = true;
    public int MaxImageBytes { get; set; } = 10 * 1024 * 1024;
    public int MaxImageMegapixels { get; set; } = 20;
}

/// <summary>Configures bounded byte, pixel, concurrency, and timeout limits for security inspection transport.</summary>
public sealed class SecurityTransportLimitsOptions
{
    public int MaxTextBytes { get; set; } = 64 * 1024;
    public int MaxImageBytes { get; set; } = 10 * 1024 * 1024;
    public int MaxImageMegapixels { get; set; } = 20;
    public int MaxFileBytes { get; set; } = 20 * 1024 * 1024;
    public int MaxResponseBytes { get; set; } = 2 * 1024 * 1024;
    public int MaxConcurrentRequests { get; set; } = 2;
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(15);
}

public sealed class DetectorOptions
{
    public bool Enabled { get; set; }
    public string? ModelId { get; set; }
    public string? Revision { get; set; }
    public string? ModelDirectory { get; set; }
    public DetectorDevice Device { get; set; } = DetectorDevice.Cpu;
    public DetectorLoadPolicy LoadPolicy { get; set; } = DetectorLoadPolicy.Startup;
    public int MaxConcurrentRequests { get; set; } = 1;
    public int? MemoryBudgetMb { get; set; }
    public double? Threshold { get; set; }
}

/// <summary>
/// Host-level observability and metering feature flags registered and validated by
/// <see cref="ServiceCollectionExtensions.AddOpenConnectObservability"/>.
/// </summary>
/// <remarks>
/// <c>OpenConnect.Core</c> has no dependency on <c>OpenConnect.Observability</c> or <c>OpenConnect.Metering</c>.
/// Calling <see cref="ServiceCollectionExtensions.AddOpenConnectObservability"/> validates these options and
/// registers <see cref="OpenConnectObservabilityConfiguration"/> in DI for host-layer adapters; it does not
/// instantiate <c>SafeActivityListener</c>, OpenTelemetry exporters, or metering ledgers.
/// </remarks>
public sealed class OpenConnectObservabilityOptions
{
    /// <summary>
    /// Indicates whether tracing should be enabled by host-layer observability wiring.
    /// Hosts must still create <c>SafeActivityListener</c> (from <c>OpenConnect.Observability</c>) before registering exporters.
    /// </summary>
    public bool EnableTracing { get; set; } = true;

    /// <summary>
    /// Indicates whether metrics collection should be enabled by host-layer observability wiring.
    /// </summary>
    public bool EnableMetrics { get; set; } = true;

    /// <summary>
    /// Indicates whether model usage metering should be enabled by host-layer metering adapters
    /// (for example <c>OpenConnect.Metering</c>).
    /// </summary>
    public bool EnableModelUsageMetering { get; set; } = true;

    /// <summary>
    /// Controls whether raw sensitive content may be recorded in telemetry. Must remain <see langword="false"/>;
    /// startup validation rejects <see langword="true"/>.
    /// </summary>
    public bool RecordSensitiveContent { get; set; } = false;
}

/// <summary>
/// Validated snapshot of <see cref="OpenConnectObservabilityOptions"/> published in DI by
/// <see cref="ServiceCollectionExtensions.AddOpenConnectObservability"/> for host-layer wiring.
/// </summary>
public sealed record OpenConnectObservabilityConfiguration(
    bool EnableTracing,
    bool EnableMetrics,
    bool EnableModelUsageMetering,
    bool RecordSensitiveContent);

public sealed class OpenConnectModelProviderOptions
{
    public string DefaultProvider { get; set; } = string.Empty;
    public string DefaultModel { get; set; } = string.Empty;
    public bool RequireVerifiedCapabilities { get; set; } = true;
    public bool AllowUnapprovedFallback { get; set; } = false;
}

public sealed class OpenConnectExecutionProfileOptions
{
    public bool EnableDirectAgent { get; set; } = true;
    public bool EnableHarnessAgent { get; set; } = true;
    public bool EnableWorkflow { get; set; } = true;
    public bool EnableDurableWorkflow { get; set; } = false;
}

public sealed class OpenConnectNatsOptions
{
    public string Url { get; set; } = string.Empty;
    public bool EnableJetStream { get; set; } = true;
    public bool EnableOutboxIntegration { get; set; } = true;
    public int MaxMessageBytes { get; set; } = 64 * 1024;
}

public sealed class OpenConnectMcpOptions
{
    public bool Enabled { get; set; } = true;
    public McpToolAccess DefaultToolAccess { get; set; } = McpToolAccess.Deny;
    public McpAuthorizationMode Authorization { get; set; } = McpAuthorizationMode.PerInvocation;
}

public sealed class OpenConnectMcpServiceOptions
{
    public string Name { get; set; } = string.Empty;
    public Uri? Endpoint { get; set; }
    public ISet<string> AllowedTools { get; } = new HashSet<string>(StringComparer.Ordinal);
}

public sealed class VoiceVadOptions
{
    public OpenConnect.Core.VadLocation Location { get; set; } = OpenConnect.Core.VadLocation.Hybrid;
    public OpenConnect.Core.VadEngine ServerEngine { get; set; } = OpenConnect.Core.VadEngine.SileroOnnx;
}

public sealed class OpenConnectVoiceOptions
{
    public bool EnableLiveTranscription { get; set; } = true;
    public bool EnableRecordedTranscription { get; set; } = true;
    public bool EnableSpeechOutput { get; set; } = true;
    public bool EnableContinuousConversation { get; set; }
    public bool EnableStreamingSpeechOutput { get; set; }
    public bool EnableSemanticTurnDetection { get; set; }
    public long MaxUtteranceAudioBytes { get; set; } = 32L * 1024 * 1024;
    public long MaxRollingSessionAudioBytes { get; set; } = 256L * 1024 * 1024;
    public int RollingSessionWindowSeconds { get; set; } = 3600;
    public int MaxBufferedOutputFrames { get; set; } = 256;
    public int PhraseFlushTimeoutMs { get; set; } = 350;
    public int MinPhraseWords { get; set; } = 8;
    public int MaxPhraseWords { get; set; } = 25;
    public bool ConservativeEndpointing { get; set; }
    public VoiceVadOptions Vad { get; } = new();
}

public sealed class ServerVadSileroOptions
{
    public string ModelPath { get; set; } = "/models/silero/silero_vad_16k_op15.onnx";
    public bool VerifyModelChecksum { get; set; } = true;
    public string? ExpectedSha256 { get; set; }
    public int SampleRate { get; set; } = 16_000;
    public int FrameSamples { get; set; } = 512;
    public float SpeechThreshold { get; set; } = 0.5f;
}

public sealed class CloudTranscriptionOptions
{
    public string Provider { get; set; } = string.Empty;
    public CloudTranscriptionMode Mode { get; set; } = CloudTranscriptionMode.Endpointing;
    public bool RequireApprovedAudioEgress { get; set; } = true;
    public bool ApprovedAudioEgressPolicy { get; set; } = false;
    public bool ProviderCapabilitiesVerified { get; set; } = false;
}

public sealed class SecurityWorkerOptions
{
    public Uri? Endpoint { get; set; }
    public bool Required { get; set; } = true;
    public bool RequireAuthenticatedTransport { get; set; } = true;
    public bool AllowInsecureLoopbackHttpInDevelopment { get; set; } = false;
    public string? BearerToken { get; set; }
    public string? CredentialReference { get; set; }
    public WorkerEngine Engine { get; set; } = WorkerEngine.Real;
    public string Environment { get; set; } = "Production";
    public DetectorOptions Rules { get; } = new() { Enabled = true };
    public DetectorOptions Gliner { get; } = new();
    public DetectorOptions GlinerPii => Gliner;
    public DetectorOptions Deberta { get; } = new();
    public DetectorOptions DebertaInjection => Deberta;
    public DetectorOptions Qwen3Guard { get; } = new();
    public DetectorOptions PaddleOcr { get; } = new();
    public DetectorOptions YuNet { get; } = new();
    public DetectorOptions Malware { get; } = new();
    public SecurityAgentToolsOptions AgentTools { get; } = new();
    public SecurityPromptInjectionOptions PromptInjection { get; } = new();
    public SecurityImageRedactionOptions ImageRedaction { get; } = new();
    public SecurityTransportLimitsOptions Limits { get; } = new();
    public ISet<string> RequiredCapabilities { get; } = new HashSet<string>(StringComparer.Ordinal);
}

public sealed class ClassificationWorkerOptions
{
    public Uri? Endpoint { get; set; }
    public bool Required { get; set; } = false;
    public bool RequireAuthenticatedTransport { get; set; } = true;
    public WorkerEngine Engine { get; set; } = WorkerEngine.Real;
    public string Environment { get; set; } = "Production";
    public string? ModelId { get; set; }
    public string? ModelRevision { get; set; }
}

public sealed class TranslationWorkerOptions
{
    public Uri? Endpoint { get; set; }
    public bool Required { get; set; } = false;
    public bool RequireAuthenticatedTransport { get; set; } = true;
    public WorkerEngine Engine { get; set; } = WorkerEngine.Real;
    public string Environment { get; set; } = "Production";
    public string? ModelId { get; set; }
    public string? ModelRevision { get; set; }
    public bool LicenseApproved { get; set; } = true;
    public ISet<string> AllowedLanguages { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
}

public sealed class InferenceWorkerOptions
{
    public Uri? Endpoint { get; set; }
    public bool Required { get; set; } = false;
    public bool UseAsDefaultModelProvider { get; set; } = false;
    public bool RequireAuthenticatedTransport { get; set; } = true;
    public WorkerEngine Engine { get; set; } = WorkerEngine.Real;
    public string Environment { get; set; } = "Production";
    public string? ModelId { get; set; }
    public string? ModelRevision { get; set; }
}

public sealed class TranscriptionWorkerOptions
{
    public Uri? Endpoint { get; set; }
    public bool Required { get; set; } = false;
    public bool UseAsDefaultTranscriber { get; set; } = false;
    public bool RequireAuthenticatedTransport { get; set; } = true;
    public WorkerEngine Engine { get; set; } = WorkerEngine.Real;
    public string Environment { get; set; } = "Production";
    public string? ModelId { get; set; }
    public string? ModelRevision { get; set; }
}

public sealed class RealtimeVoiceWorkerOptions
{
    public Uri? Endpoint { get; set; }
    public bool Required { get; set; } = false;
    public bool RequireAuthenticatedTransport { get; set; } = true;
    public WorkerEngine Engine { get; set; } = WorkerEngine.Real;
    public string Environment { get; set; } = "Production";
    public string? ModelId { get; set; }
    public string? ModelRevision { get; set; }
}

public sealed class KokoroWorkerOptions
{
    public Uri? Endpoint { get; set; }
    public string DefaultVoice { get; set; } = "af_heart";
    public string DefaultModel { get; set; } = "hexgrad/Kokoro-82M";
    public bool Required { get; set; } = false;
    public bool RequireAuthenticatedTransport { get; set; } = true;
    public WorkerEngine Engine { get; set; } = WorkerEngine.Real;
    public string Environment { get; set; } = "Production";
    public string? ModelRevision { get; set; }
}

public sealed class MmsTtsWorkerOptions
{
    public Uri? Endpoint { get; set; }
    public bool Required { get; set; } = false;
    public bool RequireAuthenticatedTransport { get; set; } = true;
    public bool LicenseApproved { get; set; } = true;
    public WorkerEngine Engine { get; set; } = WorkerEngine.Real;
    public string Environment { get; set; } = "Production";
    public string? ModelId { get; set; }
    public string? ModelRevision { get; set; }
    public ISet<string> Languages { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
}

public sealed class PlaywrightWorkerOptions
{
    public Uri? Endpoint { get; set; }
    public bool Enabled { get; set; } = true;
    public bool RequireApprovedActions { get; set; } = true;
    public bool Required { get; set; } = false;
    public bool RequireAuthenticatedTransport { get; set; } = true;
}

public sealed class OperationalAgentsWorkerOptions
{
    public WorkerHostingMode HostingMode { get; set; } = WorkerHostingMode.Embedded;
    public bool EnableScheduling { get; set; } = true;
    public bool EnableDurableRecovery { get; set; } = true;
    public bool StandaloneDeployed { get; set; } = false;
    public string HostId { get; set; } = "operational-agents";
}

public sealed class OpenConnectOutboxOptions
{
    public WorkerHostingMode HostingMode { get; set; } = WorkerHostingMode.Embedded;
    public bool EnableJetStreamPublishing { get; set; } = true;
    public bool EnableFencedClaims { get; set; } = true;
    public bool StandaloneDeployed { get; set; } = false;
    public string HostId { get; set; } = "outbox";
}
