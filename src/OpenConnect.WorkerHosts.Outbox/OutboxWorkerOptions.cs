using Microsoft.Extensions.Options;
using NATS.Client.Core;

namespace OpenConnect.WorkerHosts.Outbox;

/// <summary>Selects whether outbox dispatch runs here or in an embedded gateway dispatcher.</summary>
public enum OutboxHostingMode
{
    /// <summary>An embedded dispatcher (for example in the gateway) owns dispatch; this host must not start dispatch.</summary>
    Embedded = 0,
    /// <summary>This host is the sole dispatcher. Requires the embedded dispatcher to be disabled.</summary>
    Standalone = 1,
}

/// <summary>Configuration for the outbox relay host. Binds <c>WorkerHosts:Outbox</c>.</summary>
public sealed class OutboxWorkerOptions
{
    /// <summary>Configuration section path.</summary>
    public const string SectionName = "WorkerHosts:Outbox";

    /// <summary>Resource key of the durable supervisor lease that fences replicas.</summary>
    public const string SupervisorResourceKey = "oc/outbox/supervisor";

    /// <summary>Gets or sets the hosting mode. Defaults to standalone dispatch.</summary>
    public OutboxHostingMode Mode { get; set; } = OutboxHostingMode.Standalone;

    /// <summary>Gets or sets whether an embedded gateway dispatcher is enabled. Must be false in standalone mode.</summary>
    public bool EmbeddedDispatcherEnabled { get; set; }

    /// <summary>Gets or sets the tenant ULID (26-character Crockford Base32) that scopes the supervisor lease.</summary>
    public string TenantUlid { get; set; } = string.Empty;

    /// <summary>Gets or sets the EF provider. One of <c>npgsql</c> / <c>postgres</c> (default, same as the gateway), <c>sqlserver</c>, or <c>sqlite</c>.</summary>
    public string DatabaseProvider { get; set; } = "npgsql";

    /// <summary>Gets or sets the database connection string. Never logged.</summary>
    public string ConnectionString { get; set; } = string.Empty;

    /// <summary>Gets or sets the supervisor lease duration.</summary>
    public TimeSpan SupervisorLeaseDuration { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets or sets the relay polling interval.</summary>
    public TimeSpan PollingInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Gets or sets the maximum entries per relay batch (1-1000).</summary>
    public int BatchSize { get; set; } = 50;

    /// <summary>Gets or sets the publish attempts allowed before quarantine (1-100).</summary>
    public int MaxAttempts { get; set; } = 5;

    /// <summary>Gets or sets the NATS server URL used for JetStream publishes.</summary>
    public string NatsUrl { get; set; } = "nats://localhost:4222";

    /// <summary>Gets or sets the optional NATS username. Must be paired with <see cref="NatsPassword"/>. Never logged.</summary>
    public string? NatsUsername { get; set; }

    /// <summary>Gets or sets the optional NATS password. Must be paired with <see cref="NatsUsername"/>. Never logged.</summary>
    public string? NatsPassword { get; set; }

    /// <summary>Gets or sets the optional NATS authentication token. Mutually exclusive with username/password and <see cref="NatsCredsFile"/>. Never logged.</summary>
    public string? NatsToken { get; set; }

    /// <summary>Gets or sets the optional path to a NATS credentials (<c>.creds</c>) file. Mutually exclusive with username/password and <see cref="NatsToken"/>. Never logged.</summary>
    public string? NatsCredsFile { get; set; }

    /// <summary>Gets or sets the NATS TLS mode. Defaults to <see cref="TlsMode.Auto"/> with certificate validation enabled.</summary>
    public TlsMode NatsTlsMode { get; set; } = TlsMode.Auto;

    /// <summary>Gets or sets the optional path to a PEM-encoded CA certificate used to verify the NATS server certificate.</summary>
    public string? NatsTlsCaFile { get; set; }

    /// <summary>Gets or sets the optional path to a PEM-encoded client certificate for mTLS. Must be paired with <see cref="NatsTlsKeyFile"/>.</summary>
    public string? NatsTlsCertFile { get; set; }

    /// <summary>Gets or sets the optional path to a PEM-encoded client private key for mTLS. Must be paired with <see cref="NatsTlsCertFile"/>.</summary>
    public string? NatsTlsKeyFile { get; set; }

    /// <summary>Gets or sets the JetStream subject envelopes are published to.</summary>
    public string Subject { get; set; } = "oc.v1.notifications.inapp";
}

/// <summary>Fail-fast validation for <see cref="OutboxWorkerOptions"/>.</summary>
public sealed class OutboxWorkerOptionsValidator : IValidateOptions<OutboxWorkerOptions>
{
    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, OutboxWorkerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>();
        if (options.Mode == OutboxHostingMode.Standalone && options.EmbeddedDispatcherEnabled)
            failures.Add("outbox_standalone_requires_embedded_disabled: Standalone mode requires EmbeddedDispatcherEnabled=false so two dispatchers never publish the same entry.");
        try
        { _ = Abstractions.Ulid.Parse(options.TenantUlid); }
        catch (Exception) { failures.Add("outbox_tenant_ulid_invalid: TenantUlid must be a 26-character Crockford Base32 ULID."); }
        if (!string.Equals(options.DatabaseProvider, "npgsql", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(options.DatabaseProvider, "postgres", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(options.DatabaseProvider, "sqlserver", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(options.DatabaseProvider, "sqlite", StringComparison.OrdinalIgnoreCase))
            failures.Add("outbox_db_provider_invalid: DatabaseProvider must be npgsql, postgres, sqlserver, or sqlite.");
        if (string.IsNullOrWhiteSpace(options.ConnectionString))
            failures.Add("outbox_connection_string_missing: a database connection string is required (same EF provider/schema as the gateway).");
        if (options.SupervisorLeaseDuration < TimeSpan.FromSeconds(5) || options.SupervisorLeaseDuration > TimeSpan.FromHours(1))
            failures.Add("outbox_lease_duration_invalid: SupervisorLeaseDuration must be between 5 seconds and 1 hour.");
        if (options.PollingInterval < TimeSpan.FromMilliseconds(100) || options.PollingInterval > TimeSpan.FromMinutes(5))
            failures.Add("outbox_poll_interval_invalid: PollingInterval must be between 100ms and 5 minutes.");
        if (options.MaxAttempts is < 1 or > 100)
            failures.Add("outbox_max_attempts_invalid: MaxAttempts must be between 1 and 100.");
        if (options.BatchSize is < 1 or > 1000)
            failures.Add("outbox_batch_invalid: BatchSize must be between 1 and 1000.");
        ValidateNatsOptions(options, failures);
        if (string.IsNullOrWhiteSpace(options.Subject))
            failures.Add("outbox_subject_missing: a JetStream publish subject is required.");
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    internal static void ValidateNatsOptions(OutboxWorkerOptions options, List<string> failures)
    {
        Uri? natsUri = null;
        if (string.IsNullOrWhiteSpace(options.NatsUrl) || !Uri.TryCreate(options.NatsUrl, UriKind.Absolute, out natsUri))
            failures.Add("outbox_nats_url_invalid: NatsUrl must be an absolute NATS server URL.");

        var hasUsername = !string.IsNullOrWhiteSpace(options.NatsUsername);
        var hasPassword = !string.IsNullOrWhiteSpace(options.NatsPassword);
        var hasUserPass = hasUsername || hasPassword;
        var hasToken = !string.IsNullOrWhiteSpace(options.NatsToken);
        var hasCredsFile = !string.IsNullOrWhiteSpace(options.NatsCredsFile);

        if (hasUsername != hasPassword)
            failures.Add("outbox_nats_auth_incomplete: NatsUsername and NatsPassword must both be configured together.");

        var configuredAuthMethods = (hasUserPass ? 1 : 0) + (hasToken ? 1 : 0) + (hasCredsFile ? 1 : 0);
        if (configuredAuthMethods > 1)
            failures.Add("outbox_nats_auth_conflict: Configure at most one NATS authentication method (NatsUsername/NatsPassword, NatsToken, or NatsCredsFile).");

        if (configuredAuthMethods > 0 && natsUri is not null && !string.IsNullOrEmpty(natsUri.UserInfo))
            failures.Add("outbox_nats_auth_conflict: NATS credentials cannot be configured in both NatsUrl userinfo and WorkerHosts:Outbox auth options.");

        if (!Enum.IsDefined(options.NatsTlsMode))
            failures.Add("outbox_nats_tls_mode_invalid: NatsTlsMode must be one of Auto, Prefer, Require, Implicit, or Disable.");

        var hasCaFile = !string.IsNullOrWhiteSpace(options.NatsTlsCaFile);
        var hasCertFile = !string.IsNullOrWhiteSpace(options.NatsTlsCertFile);
        var hasKeyFile = !string.IsNullOrWhiteSpace(options.NatsTlsKeyFile);

        if (hasCertFile != hasKeyFile)
            failures.Add("outbox_nats_tls_client_cert_incomplete: NatsTlsCertFile and NatsTlsKeyFile must both be configured together.");

        if (options.NatsTlsMode == TlsMode.Disable && (hasCaFile || hasCertFile || hasKeyFile))
            failures.Add("outbox_nats_tls_conflict: NatsTlsMode=Disable cannot be combined with TLS certificate options.");

        if (options.NatsTlsMode == TlsMode.Disable && natsUri is not null && string.Equals(natsUri.Scheme, "tls", StringComparison.OrdinalIgnoreCase))
            failures.Add("outbox_nats_tls_conflict: NatsTlsMode=Disable cannot be combined with a tls:// NatsUrl.");
    }
}
