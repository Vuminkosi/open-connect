# OpenConnect.Observability

OpenTelemetry instrumentation with privacy-safe telemetry: redaction-aware activities,
listeners, and exporters (`OpenConnect.Observability`) that keep sensitive data out of
traces and metrics.

## Install

```bash
dotnet add package OpenConnect.Observability
```

Ships `net8.0`, `net9.0`, and `net10.0` assets; `net10.0` is the default for new consumers.

## How to use

```csharp
using OpenConnect.Observability;

// Register BEFORE OpenTelemetry or other exporter ActivityListeners.
using var listener = new SafeActivityListener(); // defaults to OpenConnect.* sources + TelemetryPrivacy.CreateDefault()
```

### `SafeActivityListener` scope, sampling, and ordering

- **Scope:** By default `SafeActivityListener` only listens to `OpenConnect` and
  `OpenConnect.*` `ActivitySource` instances. Foreign sources (ASP.NET Core,
  `HttpClient`, EF Core, application sources) are not subscribed to, so their tags and
  sampling decisions remain untouched. To opt additional sources into sanitization, pass
  `new SafeActivityListenerOptions { AdditionalSources = source => ... }`.
- **Sampling:** For matched sources, `SafeActivityListenerOptions.SamplingResult`
  defaults to `ActivitySamplingResult.AllData`. Set it to
  `ActivitySamplingResult.None` to defer sampling to the host's tracer/exporter while
  still sanitizing matched activities that another listener samples. Sources not matched
  by `ShouldListenTo` are never sampled by `SafeActivityListener`.
- **Ordering:** `ActivitySource` invokes `ActivityStopped` callbacks in registration
  order. Register `SafeActivityListener` **before** registering exporter listeners so
  non-allowlisted tags are stripped in place before exporters read them, or call
  `SafeExporter.ValidateAndSanitizeActivity` directly at the exporter boundary.
- **Host DI note:** `OpenConnect.Core`'s `AddOpenConnectObservability` only registers
  and validates `OpenConnectObservabilityOptions` and does not instantiate
  `SafeActivityListener`; hosts must create and dispose `SafeActivityListener`
  explicitly (for example during startup before exporter registration).

### `TelemetryPrivacyOptions` and fail-closed filtering

`TelemetryPrivacy.CreateDefault()` (and `TelemetryPrivacy.Create(options, piiDetector)`)
builds the default `ITelemetryPrivacyFilter` and `ITelemetryExportValidator`.

- The default `TelemetryPrivacyFilter` is **fail-closed**: only string attributes whose
  key and value match the six approved operational dimensions in `Instrumentation`
  (`operation`, `provider`, `model_family`, `outcome`, `mode`, `component`) and whose
  length is within `MaxAttributeLength` are emitted. **All unlisted attributes are
  always dropped.**
- `MaxAttributeLength` (1..4096) actively bounds emitted attribute value length.
- `EnableSecretDetection` is enforced as always-on (`false` is rejected by
  `TelemetryPrivacyOptionsValidator`).
- `EnablePiiDetection` gates whether an explicitly supplied bounded
  `ITelemetryPiiDetector` is attached via `TelemetryPrivacy.Create`.
- `DropUnknown`, `AllowPrompt`, `AllowCompletion`, and `AllowExceptionMessages`
  influence `TelemetryPrivacyPolicy.Decide` (`Redact` vs `Drop`), and `Mode` is
  validated for custom policy extensions; because the default `TelemetryPrivacyFilter`
  only retains `Allow` decisions, unlisted attributes are still dropped in every mode.

## License

Same terms as the OpenConnect repository.
