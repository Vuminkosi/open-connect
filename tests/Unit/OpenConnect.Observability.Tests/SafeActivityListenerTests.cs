using System.Diagnostics;
using System.Reflection;
using OpenConnect.Observability;
using Xunit;

namespace OpenConnect.Observability.Tests;

[Collection(ActivityListenerTestCollection.Name)]
public sealed class SafeActivityListenerTests
{
    [Fact]
    public void Foreign_activity_source_tags_survive_while_safe_listener_is_registered()
    {
        var sourceName = $"Contoso.Foreign.Tags.{Guid.NewGuid():N}";
        using var foreignSource = new ActivitySource(sourceName);
        using var hostListener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == sourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData
        };
        ActivitySource.AddActivityListener(hostListener);
        using var safeListener = new SafeActivityListener();

        Activity? captured;
        using (var activity = foreignSource.StartActivity("http.request"))
        {
            Assert.NotNull(activity);
            activity.SetTag("http.response.status_code", 200);
            activity.SetTag("http.request.method", "GET");
            captured = activity;
        }

        Assert.NotNull(captured);
        Assert.Equal(200, captured!.GetTagItem("http.response.status_code"));
        Assert.Equal("GET", captured.GetTagItem("http.request.method"));
    }

    [Fact]
    public void Foreign_activity_source_is_not_forced_to_all_data_sampling()
    {
        var unsampledSourceName = $"Contoso.Foreign.Unsampled.{Guid.NewGuid():N}";
        var propagationSourceName = $"Contoso.Foreign.Propagation.{Guid.NewGuid():N}";
        using var unsampledSource = new ActivitySource(unsampledSourceName);
        using var propagationSource = new ActivitySource(propagationSourceName);
        using var safeListener = new SafeActivityListener();

        using (var unsampled = unsampledSource.StartActivity("should-not-start"))
        {
            Assert.Null(unsampled);
        }

        using var hostPropagationListener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == propagationSourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.PropagationData
        };
        ActivitySource.AddActivityListener(hostPropagationListener);

        using var propagated = propagationSource.StartActivity("host-decides");
        Assert.NotNull(propagated);
        Assert.False(propagated.IsAllDataRequested);
    }

    [Fact]
    public void Opt_in_additional_sources_are_sanitized()
    {
        var optInName = $"Contoso.OptIn.{Guid.NewGuid():N}";
        using var optInSource = new ActivitySource(optInName);
        using var safeListener = new SafeActivityListener(options: new SafeActivityListenerOptions
        {
            AdditionalSources = source => source.Name == optInName
        });

        Activity? captured;
        using (var activity = optInSource.StartActivity("op"))
        {
            Assert.NotNull(activity);
            activity.SetTag("operation", "chat");
            activity.SetTag("http.response.status_code", 200);
            captured = activity;
        }

        Assert.NotNull(captured);
        Assert.Equal("chat", captured!.GetTagItem("operation"));
        Assert.Null(captured.GetTagItem("http.response.status_code"));
    }

    [Fact]
    public void Sampling_result_none_defers_sampling_to_host_while_sanitizing_openconnect_activities()
    {
        var sourceName = $"OpenConnect.CustomTest.{Guid.NewGuid():N}";
        using var ocSource = new ActivitySource(sourceName);
        using var safeListener = new SafeActivityListener(options: new SafeActivityListenerOptions
        {
            SamplingResult = ActivitySamplingResult.None
        });

        // Without a host sampler, SamplingResult.None does not force activity creation.
        using (var unsampled = ocSource.StartActivity("deferred"))
        {
            Assert.Null(unsampled);
        }

        // When a host listener samples the OpenConnect.* source, SafeActivityListener still sanitizes on stop.
        using var hostSampler = new ActivityListener
        {
            ShouldListenTo = source => source.Name == sourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData
        };
        ActivitySource.AddActivityListener(hostSampler);

        Activity? captured;
        using (var activity = ocSource.StartActivity("sampled-by-host"))
        {
            Assert.NotNull(activity);
            activity.SetTag("operation", "chat");
            activity.SetTag("prompt", "synthetic sensitive prompt");
            captured = activity;
        }

        Assert.NotNull(captured);
        Assert.Equal("chat", captured!.GetTagItem("operation"));
        Assert.Null(captured.GetTagItem("prompt"));
    }

    [Fact]
    public void Exporter_listener_registered_after_safe_listener_observes_sanitized_tags()
    {
        var sourceName = $"OpenConnect.Ordering.{Guid.NewGuid():N}";
        using var source = new ActivitySource(sourceName);

        KeyValuePair<string, object?>[]? tagsSeenByBeforeExporter = null;
        KeyValuePair<string, object?>[]? tagsSeenByAfterExporter = null;

        using var exporterBefore = new ActivityListener
        {
            ShouldListenTo = s => s.Name == sourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity => tagsSeenByBeforeExporter = activity.TagObjects.ToArray()
        };
        ActivitySource.AddActivityListener(exporterBefore);

        using var safeListener = new SafeActivityListener();

        using var exporterAfter = new ActivityListener
        {
            ShouldListenTo = s => s.Name == sourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity => tagsSeenByAfterExporter = activity.TagObjects.ToArray()
        };
        ActivitySource.AddActivityListener(exporterAfter);

        using (var activity = source.StartActivity("order-check"))
        {
            Assert.NotNull(activity);
            activity.SetTag("operation", "chat");
            activity.SetTag("authorization", "Bearer synthetic-token");
        }

        // Exporter registered BEFORE SafeActivityListener runs before sanitization unless it calls SafeExporter.
        Assert.NotNull(tagsSeenByBeforeExporter);
        Assert.Contains(tagsSeenByBeforeExporter!, tag => tag.Key == "authorization");

        // Exporter registered AFTER SafeActivityListener observes only the sanitized allowlisted tags.
        Assert.NotNull(tagsSeenByAfterExporter);
        Assert.Single(tagsSeenByAfterExporter!);
        Assert.Equal("operation", tagsSeenByAfterExporter![0].Key);
        Assert.Equal("chat", tagsSeenByAfterExporter[0].Value);
    }

    [Fact]
    public void Enable_secret_detection_cannot_be_disabled()
    {
        var validator = new TelemetryPrivacyOptionsValidator();
        Assert.Throws<ArgumentException>(() => validator.Validate(new TelemetryPrivacyOptions { EnableSecretDetection = false }));
    }

    [Fact]
    public void Telemetry_privacy_create_wires_pii_detector_only_when_enabled()
    {
        var piiDetector = new CountingPiiDetector();
        var (disabledFilter, _) = TelemetryPrivacy.Create(new TelemetryPrivacyOptions { EnablePiiDetection = false }, piiDetector);
        disabledFilter.Filter([new("operation", "chat")]);
        Assert.Equal(0, piiDetector.Calls);

        var (enabledFilter, _) = TelemetryPrivacy.Create(new TelemetryPrivacyOptions { EnablePiiDetection = true }, piiDetector);
        enabledFilter.Filter([new("operation", "chat")]);
        Assert.Equal(1, piiDetector.Calls);
    }

    [Fact]
    public void Every_public_option_on_TelemetryPrivacyOptions_has_a_source_reader()
    {
        var repoRoot = LocateRepoRoot();
        var sourceDir = Path.Combine(repoRoot, "src", "OpenConnect.Observability");
        var sourceText = string.Join(
            Environment.NewLine,
            Directory.GetFiles(sourceDir, "*.cs", SearchOption.AllDirectories)
                .Select(File.ReadAllText));

        var properties = typeof(TelemetryPrivacyOptions).GetProperties(BindingFlags.Public | BindingFlags.Instance);
        Assert.NotEmpty(properties);

        foreach (var property in properties)
        {
            var token = "." + property.Name;
            Assert.True(
                sourceText.Contains(token, StringComparison.Ordinal),
                $"TelemetryPrivacyOptions.{property.Name} has no reader in src/OpenConnect.Observability.");
        }
    }

    private static string LocateRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "OpenConnect.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate repository root containing OpenConnect.slnx.");
    }

    private sealed class CountingPiiDetector : ITelemetryPiiDetector
    {
        public int Calls { get; private set; }
        public bool IsPersonalData(string name, object? value)
        {
            Calls++;
            return false;
        }
    }
}
