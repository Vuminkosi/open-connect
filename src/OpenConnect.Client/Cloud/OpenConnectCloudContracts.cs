namespace OpenConnect.Client.Cloud;

public sealed record CloudReadinessResult(
    string Status,
    IReadOnlyList<string> Capabilities);

public sealed record CloudCapabilityDescriptor(
    string Capability,
    string Status,
    bool StreamingSupported);

public sealed record CloudCapabilitiesResult(
    IReadOnlyList<CloudCapabilityDescriptor> Capabilities,
    string? TraceId = null);

public sealed record CloudClassificationInput(
    string? Text = null,
    string? InputRef = null);

public sealed record CloudClassificationConfiguration(
    string? LabelSetVersion = null,
    string? LocaleHint = null,
    double? Threshold = null,
    int? MaxLabels = null);

public sealed record CloudClassificationRequest(
    CloudClassificationInput Input,
    CloudClassificationConfiguration? Configuration = null,
    string? RequestId = null,
    DateTimeOffset? ExpiresAtUtc = null);

public sealed record CloudClassificationResult(
    IReadOnlyList<string> Labels,
    IReadOnlyDictionary<string, double> Scores,
    bool Abstained,
    string ModelRevision,
    string LabelSetVersion);

public sealed record CloudClassificationResponse(
    string SchemaVersion,
    string RequestId,
    string TraceId,
    CloudClassificationResult Result);

public sealed record CloudChatMessage(
    string Role,
    string Content)
{
    [System.Text.Json.Serialization.JsonPropertyName("tool_call_id")]
    public string? ToolCallId { get; init; }
    public string? Name { get; init; }
    [System.Text.Json.Serialization.JsonPropertyName("tool_calls")]
    public IReadOnlyList<CloudChatToolCall>? ToolCalls { get; init; }
}

public sealed record CloudChatFunction(string Name, System.Text.Json.JsonElement Parameters, string? Description = null);

public sealed record CloudChatTool(string Type, CloudChatFunction Function);

public sealed record CloudChatFunctionCall(string Name, string Arguments);

public sealed record CloudChatToolCall(string Id, string Type, CloudChatFunctionCall Function);

public sealed record CloudChatInput(
    IReadOnlyList<CloudChatMessage> Messages,
    int MaxTokens = 1024,
    bool Stream = false)
{
    public IReadOnlyList<CloudChatTool>? Tools { get; init; }
    [System.Text.Json.Serialization.JsonPropertyName("tool_choice")]
    public string? ToolChoice { get; init; }
}

public sealed record CloudChatRequest(
    string ModelId,
    CloudChatInput Input,
    string? RequestId = null,
    DateTimeOffset? ExpiresAtUtc = null);

public sealed record CloudTokenUsage(
    int InputTokens,
    int OutputTokens);

public sealed record CloudChatResponse(
    string SchemaVersion,
    string RequestId,
    string ModelId,
    string TraceId,
    string Output,
    CloudTokenUsage Usage)
{
    public IReadOnlyList<CloudChatToolCall>? ToolCalls { get; init; }
    /// <summary>Provider completion status, when supplied by the gateway.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? FinishReason { get; init; }
}

public enum CloudChatStreamEventKind
{
    Started = 0,
    Delta = 1,
    Completed = 2,
    Error = 3,
    Canceled = 4,
}

public sealed record CloudChatStreamEvent(
    string SchemaVersion,
    string RequestId,
    string? ClaimId,
    string ModelId,
    string? TraceId,
    CloudChatStreamEventKind Kind,
    int Sequence,
    string? Delta = null,
    CloudTokenUsage? Usage = null,
    string? Mode = null,
    string? ErrorCode = null,
    string? ErrorReason = null)
{
    /// <summary>Screened tool calls on a buffered terminal event, when supplied.</summary>
    public IReadOnlyList<CloudChatToolCall>? ToolCalls { get; init; }
    /// <summary>Provider completion status on a buffered terminal event, when available.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? FinishReason { get; init; }
}

public sealed record CloudLiveUIAvailableAction(
    string Target,
    string Action,
    string? Label = null);

public sealed record CloudLiveUIContext(
    string Route,
    IReadOnlyList<CloudLiveUIAvailableAction> AvailableActions);

public sealed record CloudLiveUIGenerationOptions(
    int MaxActions = 8,
    int MaxOutputTokens = 256);

public sealed record CloudLiveUIPlanInput(
    string SchemaVersion,
    string Intent,
    CloudLiveUIContext Context,
    CloudLiveUIGenerationOptions Generation);

public sealed record CloudLiveUIPlanRequest(
    CloudLiveUIPlanInput Input,
    string? RequestId = null,
    DateTimeOffset? ExpiresAtUtc = null);

public sealed record CloudLiveUIPlannedAction(
    string Type,
    string Target,
    string? Value = null);

public sealed record CloudLiveUIPlan(
    string SchemaVersion,
    IReadOnlyList<CloudLiveUIPlannedAction> Actions);

public sealed record CloudLiveUIPlanResponse(
    string SchemaVersion,
    string RequestId,
    string TraceId,
    string Provider,
    CloudLiveUIPlan Plan);

public sealed record CloudSpeechSynthesisInput(
    string Text,
    string VoiceId = "af_heart",
    string Locale = "en-US",
    string Format = "wav");

public sealed record CloudSpeechSynthesisRequest(
    CloudSpeechSynthesisInput Input,
    string? RequestId = null,
    DateTimeOffset? ExpiresAtUtc = null);

public sealed record CloudSpeechSynthesisResult(
    string Format,
    int SampleRateHz,
    int Channels,
    string VoiceId,
    string Locale,
    string AudioBase64)
{
    private const int MaxBase64Length = 7_680_060;

    public byte[] GetAudioBytes()
    {
        if (string.IsNullOrWhiteSpace(AudioBase64) || AudioBase64.Length > MaxBase64Length)
        {
            throw new InvalidDataException("Audio payload is empty or exceeds the maximum supported size.");
        }

        return Convert.FromBase64String(AudioBase64);
    }
}

public sealed record CloudSpeechSynthesisResponse(
    string SchemaVersion,
    string RequestId,
    string TraceId,
    CloudSpeechSynthesisResult Result);

public sealed record CloudAnalyticsForecastInput(
    IReadOnlyList<string> Timestamps,
    int IntervalSeconds,
    int SeasonalPeriod,
    int Horizon);

public sealed record CloudAnalyticsInput(
    string Feature,
    string Unit,
    string Lineage,
    IReadOnlyList<double?> Values,
    double? Threshold = null,
    CloudAnalyticsForecastInput? Forecast = null,
    bool? Trend = null);

public sealed record CloudAnalyticsRequest(
    CloudAnalyticsInput Input,
    string? RequestId = null,
    DateTimeOffset? ExpiresAtUtc = null);

public sealed record CloudAnalyticsAnomaly(
    int Index,
    double Value,
    [property: System.Text.Json.Serialization.JsonPropertyName("robust_score")] double RobustScore);

public sealed record CloudAnalyticsForecastPoint(
    string Timestamp,
    double Value,
    double Lower,
    double Upper);

public sealed record CloudAnalyticsForecastBacktest(
    int Samples,
    [property: System.Text.Json.Serialization.JsonPropertyName("mean_absolute_error")] double MeanAbsoluteError,
    [property: System.Text.Json.Serialization.JsonPropertyName("naive_mean_absolute_error")] double NaiveMeanAbsoluteError,
    [property: System.Text.Json.Serialization.JsonPropertyName("residual_lower")] double ResidualLower,
    [property: System.Text.Json.Serialization.JsonPropertyName("residual_upper")] double ResidualUpper);

public sealed record CloudAnalyticsForecastResult(
    [property: System.Text.Json.Serialization.JsonPropertyName("algorithm_version")] string AlgorithmVersion,
    [property: System.Text.Json.Serialization.JsonPropertyName("interval_seconds")] int IntervalSeconds,
    [property: System.Text.Json.Serialization.JsonPropertyName("seasonal_period")] int SeasonalPeriod,
    [property: System.Text.Json.Serialization.JsonPropertyName("sample_size")] int SampleSize,
    [property: System.Text.Json.Serialization.JsonPropertyName("observed_count")] int ObservedCount,
    double Coverage,
    IReadOnlyList<CloudAnalyticsForecastPoint> Points,
    CloudAnalyticsForecastBacktest? Backtest,
    IReadOnlyList<string> Warnings);

public sealed record CloudAnalyticsTrendResult(
    [property: System.Text.Json.Serialization.JsonPropertyName("algorithm_version")] string AlgorithmVersion,
    [property: System.Text.Json.Serialization.JsonPropertyName("sample_size")] int SampleSize,
    [property: System.Text.Json.Serialization.JsonPropertyName("observed_count")] int ObservedCount,
    [property: System.Text.Json.Serialization.JsonPropertyName("slope_per_sample")] double? SlopePerSample,
    IReadOnlyList<string> Warnings);

public sealed record CloudAnalyticsResult(
    string Feature,
    string Unit,
    string Lineage,
    [property: System.Text.Json.Serialization.JsonPropertyName("sample_size")] int SampleSize,
    [property: System.Text.Json.Serialization.JsonPropertyName("observed_count")] int ObservedCount,
    [property: System.Text.Json.Serialization.JsonPropertyName("missing_count")] int MissingCount,
    double Coverage,
    double? Minimum,
    double? Maximum,
    double? Median,
    [property: System.Text.Json.Serialization.JsonPropertyName("median_absolute_deviation")] double? MedianAbsoluteDeviation,
    double Threshold,
    IReadOnlyList<CloudAnalyticsAnomaly> Anomalies,
    IReadOnlyList<string> Warnings,
    [property: System.Text.Json.Serialization.JsonPropertyName("algorithm_version")] string AlgorithmVersion,
    CloudAnalyticsForecastResult? Forecast = null,
    CloudAnalyticsTrendResult? Trend = null);

public sealed record CloudAnalyticsUsage(
    int ComputeMilliseconds);

public sealed record CloudAnalyticsResponse(
    string SchemaVersion,
    string RequestId,
    string TraceId,
    CloudAnalyticsResult Result,
    CloudAnalyticsUsage Usage);

public sealed record CloudKnowledgeEmbedInput(
    string InputKind,
    IReadOnlyList<string> Texts);

public sealed record CloudKnowledgeEmbedRequest(
    CloudKnowledgeEmbedInput Input,
    string? RequestId = null,
    DateTimeOffset? ExpiresAtUtc = null);

public sealed record CloudKnowledgeEmbeddingItem(
    IReadOnlyList<double> Vector,
    bool Truncated,
    double Norm);

public sealed record CloudKnowledgeEmbedResult(
    IReadOnlyList<CloudKnowledgeEmbeddingItem> Items,
    [property: System.Text.Json.Serialization.JsonPropertyName("model_id")] string ModelId,
    string Fingerprint,
    int Dimension,
    [property: System.Text.Json.Serialization.JsonPropertyName("space_id")] string SpaceId);

public sealed record CloudKnowledgeEmbedResponse(
    string SchemaVersion,
    string RequestId,
    string TraceId,
    CloudKnowledgeEmbedResult Result);
