using System.Diagnostics;

namespace OpenConnect.Observability;

/// <summary>
/// Configures which <see cref="ActivitySource"/> instances <see cref="SafeActivityListener"/> subscribes to
/// and what sampling decision it returns for matched sources.
/// </summary>
public sealed class SafeActivityListenerOptions
{
    /// <summary>
    /// Optional predicate selecting additional non-OpenConnect <see cref="ActivitySource"/> instances to sanitize.
    /// When <see langword="null"/>, only <c>OpenConnect</c> and <c>OpenConnect.*</c> sources are listened to;
    /// foreign sources are neither sampled nor modified by <see cref="SafeActivityListener"/>.
    /// </summary>
    public Func<ActivitySource, bool>? AdditionalSources { get; set; }

    /// <summary>
    /// Sampling decision returned for matched sources. Defaults to <see cref="ActivitySamplingResult.AllData"/>
    /// so matched OpenConnect activities are recorded and sanitized. Set to <see cref="ActivitySamplingResult.None"/>
    /// to defer sampling decisions entirely to the host's tracer/exporter while still sanitizing matched activities
    /// that other listeners sample.
    /// </summary>
    public ActivitySamplingResult SamplingResult { get; set; } = ActivitySamplingResult.AllData;
}

/// <summary>
/// Applies an <see cref="ITelemetryPrivacyFilter"/> in place when a matched <see cref="Activity"/> stops.
/// </summary>
/// <remarks>
/// <para>
/// <b>Scope:</b> By default this listener only subscribes to <c>OpenConnect</c> and <c>OpenConnect.*</c>
/// <see cref="ActivitySource"/> instances so foreign instrumentation (such as ASP.NET Core, HttpClient, or EF Core)
/// retains its own tags and sampling decisions. Use <see cref="SafeActivityListenerOptions.AdditionalSources"/> to
/// opt additional sources into privacy sanitization.
/// </para>
/// <para>
/// <b>Ordering:</b> <see cref="ActivitySource"/> invokes <see cref="ActivityListener.ActivityStopped"/> callbacks in
/// listener registration order. Register <see cref="SafeActivityListener"/> <em>before</em> registering exporter
/// listeners so non-allowlisted tags are removed before exporters read them, or invoke
/// <see cref="SafeExporter.ValidateAndSanitizeActivity"/> directly at the exporter boundary.
/// </para>
/// </remarks>
public sealed class SafeActivityListener : IDisposable
{
    private readonly ActivityListener _listener;

    /// <summary>
    /// Creates a listener scoped to <c>OpenConnect</c> and <c>OpenConnect.*</c> sources by default,
    /// using the default privacy filter when <paramref name="filter"/> is <see langword="null"/> and
    /// default <see cref="SafeActivityListenerOptions"/> when <paramref name="options"/> is <see langword="null"/>.
    /// </summary>
    public SafeActivityListener(ITelemetryPrivacyFilter? filter = null, SafeActivityListenerOptions? options = null)
    {
        filter ??= TelemetryPrivacy.CreateDefault().Filter;
        var resolvedOptions = options ?? new SafeActivityListenerOptions();
        if (!Enum.IsDefined(resolvedOptions.SamplingResult))
            throw new ArgumentOutOfRangeException(nameof(options), "SamplingResult must be a defined ActivitySamplingResult value.");

        var additionalSources = resolvedOptions.AdditionalSources;
        var samplingResult = resolvedOptions.SamplingResult;
        _listener = new ActivityListener
        {
            ShouldListenTo = source => IsOpenConnectSource(source) || (additionalSources?.Invoke(source) ?? false),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => samplingResult,
            ActivityStopped = activity => SafeExporter.ValidateAndSanitizeActivity(activity, filter)
        };
        ActivitySource.AddActivityListener(_listener);
    }

    private static bool IsOpenConnectSource(ActivitySource source) =>
        source.Name.Equals("OpenConnect", StringComparison.Ordinal) ||
        source.Name.StartsWith("OpenConnect.", StringComparison.Ordinal);

    public void Dispose() => _listener.Dispose();
}
