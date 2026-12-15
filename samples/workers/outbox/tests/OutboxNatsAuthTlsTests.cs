using Microsoft.Extensions.Logging;
using NATS.Client.Core;
using OpenConnect.WorkerHosts.Outbox;
using Xunit;

namespace OpenConnect.Samples.Workers.Outbox.Tests;

public sealed class OutboxNatsAuthTlsTests
{
    private const string TenantUlid = "01ARZ3NDEKTSV4RRFFQ69G5FAV";
    private const string TestSecret = "do-not-use-in-prod-canary-nats-password-987654";
    private const string SecretToken = "canary-nats-token-abcdef";
    private const string SecretCredsPath = "/run/secrets/canary-nats.creds";

    private static OutboxWorkerOptions ValidBaseOptions() => new()
    {
        Mode = OutboxHostingMode.Standalone,
        EmbeddedDispatcherEnabled = false,
        TenantUlid = TenantUlid,
        DatabaseProvider = "sqlite",
        ConnectionString = "Data Source=:memory:",
        NatsUrl = "nats://127.0.0.1:4222",
        Subject = "oc.v1.notifications.inapp",
    };

    [Fact]
    public void Validator_accepts_default_nats_url_only()
    {
        var result = new OutboxWorkerOptionsValidator().Validate(null, ValidBaseOptions());
        Assert.True(result.Succeeded, result.FailureMessage);
    }

    [Fact]
    public void Validator_accepts_username_and_password_auth()
    {
        var options = ValidBaseOptions();
        options.NatsUsername = "openconnect";
        options.NatsPassword = "do-not-use-in-prod-canary-nats-password-987654";

        var result = new OutboxWorkerOptionsValidator().Validate(null, options);
        Assert.True(result.Succeeded, result.FailureMessage);
    }

    [Fact]
    public void Validator_accepts_token_auth()
    {
        var options = ValidBaseOptions();
        options.NatsToken = SecretToken;

        var result = new OutboxWorkerOptionsValidator().Validate(null, options);
        Assert.True(result.Succeeded, result.FailureMessage);
    }

    [Fact]
    public void Validator_accepts_creds_file_auth()
    {
        var options = ValidBaseOptions();
        options.NatsCredsFile = SecretCredsPath;

        var result = new OutboxWorkerOptionsValidator().Validate(null, options);
        Assert.True(result.Succeeded, result.FailureMessage);
    }

    [Fact]
    public void Validator_accepts_legacy_url_userinfo_when_no_explicit_auth_options_are_set()
    {
        var options = ValidBaseOptions();
        options.NatsUrl = "nats://openconnect:secret@127.0.0.1:4222/";

        var result = new OutboxWorkerOptionsValidator().Validate(null, options);
        Assert.True(result.Succeeded, result.FailureMessage);
    }

    [Theory]
    [InlineData(TlsMode.Auto)]
    [InlineData(TlsMode.Prefer)]
    [InlineData(TlsMode.Require)]
    [InlineData(TlsMode.Implicit)]
    [InlineData(TlsMode.Disable)]
    public void Validator_accepts_all_defined_tls_modes(TlsMode mode)
    {
        var options = ValidBaseOptions();
        options.NatsTlsMode = mode;

        var result = new OutboxWorkerOptionsValidator().Validate(null, options);
        Assert.True(result.Succeeded, result.FailureMessage);
    }

    [Fact]
    public void Validator_accepts_tls_ca_and_mutual_tls_cert_pair()
    {
        var options = ValidBaseOptions();
        options.NatsUrl = "tls://nats.internal:4222";
        options.NatsTlsMode = TlsMode.Require;
        options.NatsTlsCaFile = "/etc/ssl/nats/ca.pem";
        options.NatsTlsCertFile = "/etc/ssl/nats/client.pem";
        options.NatsTlsKeyFile = "/etc/ssl/nats/client-key.pem";

        var result = new OutboxWorkerOptionsValidator().Validate(null, options);
        Assert.True(result.Succeeded, result.FailureMessage);
    }

    [Fact]
    public void Validator_rejects_username_without_password_without_leaking_values()
    {
        var options = ValidBaseOptions();
        options.NatsUsername = "canary-nats-user";

        var result = new OutboxWorkerOptionsValidator().Validate(null, options);
        Assert.True(result.Failed);
        Assert.Contains(result.Failures, message => message.StartsWith("outbox_nats_auth_incomplete:", StringComparison.Ordinal));
        Assert.DoesNotContain("canary-nats-user", result.FailureMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void Validator_rejects_password_without_username_without_leaking_secret()
    {
        var options = ValidBaseOptions();
        options.NatsPassword = "do-not-use-in-prod-canary-nats-password-987654";

        var result = new OutboxWorkerOptionsValidator().Validate(null, options);
        Assert.True(result.Failed);
        Assert.Contains(result.Failures, message => message.StartsWith("outbox_nats_auth_incomplete:", StringComparison.Ordinal));
        Assert.DoesNotContain(TestSecret, result.FailureMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void Validator_rejects_contradictory_auth_methods_without_leaking_secrets()
    {
        var userPassAndToken = ValidBaseOptions();
        userPassAndToken.NatsUsername = "openconnect";
        userPassAndToken.NatsPassword = "do-not-use-in-prod-canary-nats-password-987654";
        userPassAndToken.NatsToken = SecretToken;

        var r1 = new OutboxWorkerOptionsValidator().Validate(null, userPassAndToken);
        Assert.True(r1.Failed);
        Assert.Contains(r1.Failures, message => message.StartsWith("outbox_nats_auth_conflict:", StringComparison.Ordinal));
        Assert.DoesNotContain(TestSecret, r1.FailureMessage, StringComparison.Ordinal);
        Assert.DoesNotContain(SecretToken, r1.FailureMessage, StringComparison.Ordinal);

        var tokenAndCreds = ValidBaseOptions();
        tokenAndCreds.NatsToken = SecretToken;
        tokenAndCreds.NatsCredsFile = SecretCredsPath;

        var r2 = new OutboxWorkerOptionsValidator().Validate(null, tokenAndCreds);
        Assert.True(r2.Failed);
        Assert.Contains(r2.Failures, message => message.StartsWith("outbox_nats_auth_conflict:", StringComparison.Ordinal));
        Assert.DoesNotContain(SecretToken, r2.FailureMessage, StringComparison.Ordinal);
        Assert.DoesNotContain(SecretCredsPath, r2.FailureMessage, StringComparison.Ordinal);

        var urlUserInfoAndExplicit = ValidBaseOptions();
        urlUserInfoAndExplicit.NatsUrl = $"nats://openconnect:{TestSecret}@127.0.0.1:4222/";
        urlUserInfoAndExplicit.NatsToken = SecretToken;

        var r3 = new OutboxWorkerOptionsValidator().Validate(null, urlUserInfoAndExplicit);
        Assert.True(r3.Failed);
        Assert.Contains(r3.Failures, message => message.StartsWith("outbox_nats_auth_conflict:", StringComparison.Ordinal));
        Assert.DoesNotContain(TestSecret, r3.FailureMessage, StringComparison.Ordinal);
        Assert.DoesNotContain(SecretToken, r3.FailureMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void Validator_rejects_invalid_or_contradictory_tls_options()
    {
        var invalidMode = ValidBaseOptions();
        invalidMode.NatsTlsMode = (TlsMode)999;
        var r1 = new OutboxWorkerOptionsValidator().Validate(null, invalidMode);
        Assert.True(r1.Failed);
        Assert.Contains(r1.Failures, message => message.StartsWith("outbox_nats_tls_mode_invalid:", StringComparison.Ordinal));

        var certWithoutKey = ValidBaseOptions();
        certWithoutKey.NatsTlsCertFile = "/etc/ssl/nats/client.pem";
        var r2 = new OutboxWorkerOptionsValidator().Validate(null, certWithoutKey);
        Assert.True(r2.Failed);
        Assert.Contains(r2.Failures, message => message.StartsWith("outbox_nats_tls_client_cert_incomplete:", StringComparison.Ordinal));

        var keyWithoutCert = ValidBaseOptions();
        keyWithoutCert.NatsTlsKeyFile = "/etc/ssl/nats/client-key.pem";
        var r3 = new OutboxWorkerOptionsValidator().Validate(null, keyWithoutCert);
        Assert.True(r3.Failed);
        Assert.Contains(r3.Failures, message => message.StartsWith("outbox_nats_tls_client_cert_incomplete:", StringComparison.Ordinal));

        var disableWithCa = ValidBaseOptions();
        disableWithCa.NatsTlsMode = TlsMode.Disable;
        disableWithCa.NatsTlsCaFile = "/etc/ssl/nats/ca.pem";
        var r4 = new OutboxWorkerOptionsValidator().Validate(null, disableWithCa);
        Assert.True(r4.Failed);
        Assert.Contains(r4.Failures, message => message.StartsWith("outbox_nats_tls_conflict:", StringComparison.Ordinal));

        var disableWithTlsScheme = ValidBaseOptions();
        disableWithTlsScheme.NatsUrl = "tls://nats.internal:4222";
        disableWithTlsScheme.NatsTlsMode = TlsMode.Disable;
        var r5 = new OutboxWorkerOptionsValidator().Validate(null, disableWithTlsScheme);
        Assert.True(r5.Failed);
        Assert.Contains(r5.Failures, message => message.StartsWith("outbox_nats_tls_conflict:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Publisher_preserves_default_behavior_when_only_nats_url_is_configured()
    {
        await using var publisher = new NatsJetStreamPublisher(ValidBaseOptions(), "openconnect-outbox-host");
        Assert.Equal("nats://127.0.0.1:4222", publisher.ConnectionOptions.Url);
        Assert.Equal("openconnect-outbox-host", publisher.ConnectionOptions.Name);
        Assert.Equal(NatsAuthOpts.Default, publisher.ConnectionOptions.AuthOpts);
        Assert.Equal(TlsMode.Auto, publisher.ConnectionOptions.TlsOpts.Mode);
        Assert.False(publisher.ConnectionOptions.TlsOpts.InsecureSkipVerify);
        Assert.Null(publisher.ConnectionOptions.TlsOpts.CaFile);
        Assert.Null(publisher.ConnectionOptions.TlsOpts.CertFile);
        Assert.Null(publisher.ConnectionOptions.TlsOpts.KeyFile);
    }

    [Fact]
    public async Task Publisher_applies_user_password_and_tls_options_with_verification_enabled()
    {
        var options = ValidBaseOptions();
        options.NatsUrl = "tls://nats.internal:4222";
        options.NatsUsername = "openconnect";
        options.NatsPassword = "do-not-use-in-prod-canary-nats-password-987654";
        options.NatsTlsMode = TlsMode.Require;
        options.NatsTlsCaFile = "/etc/ssl/nats/ca.pem";
        options.NatsTlsCertFile = "/etc/ssl/nats/client.pem";
        options.NatsTlsKeyFile = "/etc/ssl/nats/client-key.pem";

        await using var publisher = new NatsJetStreamPublisher(options, "openconnect-outbox-host");
        Assert.Equal("openconnect", publisher.ConnectionOptions.AuthOpts.Username);
        Assert.Equal(TestSecret, publisher.ConnectionOptions.AuthOpts.Password);
        Assert.Null(publisher.ConnectionOptions.AuthOpts.Token);
        Assert.Null(publisher.ConnectionOptions.AuthOpts.CredsFile);

        Assert.Equal(TlsMode.Require, publisher.ConnectionOptions.TlsOpts.Mode);
        Assert.False(publisher.ConnectionOptions.TlsOpts.InsecureSkipVerify);
        Assert.Equal("/etc/ssl/nats/ca.pem", publisher.ConnectionOptions.TlsOpts.CaFile);
        Assert.Equal("/etc/ssl/nats/client.pem", publisher.ConnectionOptions.TlsOpts.CertFile);
        Assert.Equal("/etc/ssl/nats/client-key.pem", publisher.ConnectionOptions.TlsOpts.KeyFile);
    }

    [Fact]
    public async Task Publisher_applies_token_and_creds_file_auth_options()
    {
        var tokenOptions = ValidBaseOptions();
        tokenOptions.NatsToken = SecretToken;
        await using var tokenPublisher = new NatsJetStreamPublisher(tokenOptions, "openconnect-outbox-host");
        Assert.Equal(SecretToken, tokenPublisher.ConnectionOptions.AuthOpts.Token);
        Assert.Null(tokenPublisher.ConnectionOptions.AuthOpts.Username);
        Assert.Null(tokenPublisher.ConnectionOptions.AuthOpts.Password);
        Assert.Null(tokenPublisher.ConnectionOptions.AuthOpts.CredsFile);

        var credsOptions = ValidBaseOptions();
        credsOptions.NatsCredsFile = SecretCredsPath;
        await using var credsPublisher = new NatsJetStreamPublisher(credsOptions, "openconnect-outbox-host");
        Assert.Equal(SecretCredsPath, credsPublisher.ConnectionOptions.AuthOpts.CredsFile);
        Assert.Null(credsPublisher.ConnectionOptions.AuthOpts.Token);
        Assert.Null(credsPublisher.ConnectionOptions.AuthOpts.Username);
        Assert.Null(credsPublisher.ConnectionOptions.AuthOpts.Password);
    }

    [Fact]
    public void Publisher_rejects_contradictory_options_and_never_logs_or_throws_secrets()
    {
        var options = ValidBaseOptions();
        options.NatsUsername = "openconnect";
        options.NatsPassword = "do-not-use-in-prod-canary-nats-password-987654";
        options.NatsToken = SecretToken;

        var ex = Assert.Throws<InvalidOperationException>(() => NatsJetStreamPublisher.BuildNatsOpts(options, "openconnect-outbox-host"));
        Assert.Contains("outbox_nats_auth_conflict:", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(TestSecret, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(SecretToken, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Publisher_with_logger_factory_never_logs_configured_secrets_on_failed_connect()
    {
        var logs = new List<string>();
        using var loggerFactory = new CapturingLoggerFactory(logs);

        var options = ValidBaseOptions();
        options.NatsUrl = "nats://127.0.0.1:1";
        options.NatsUsername = "openconnect";
        options.NatsPassword = "do-not-use-in-prod-canary-nats-password-987654";

        var natsOpts = NatsJetStreamPublisher.BuildNatsOpts(options, "openconnect-outbox-host") with
        {
            LoggerFactory = loggerFactory,
            ConnectTimeout = TimeSpan.FromMilliseconds(200),
            MaxReconnectRetry = 0,
        };

        await using var publisher = new NatsJetStreamPublisher(natsOpts);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => publisher.ConnectAsync(cts.Token));

        Assert.DoesNotContain(TestSecret, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(logs, entry => entry.Contains(TestSecret, StringComparison.Ordinal));
    }

    [Fact]
    public void Host_program_wires_publisher_from_validated_outbox_worker_options()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "OpenConnect.slnx")))
            root = root.Parent;
        Assert.NotNull(root);

        var program = File.ReadAllText(Path.Combine(root.FullName, "src", "OpenConnect.WorkerHosts.Outbox", "Program.cs"));
        Assert.Contains("new NatsJetStreamPublisher(services.GetRequiredService<IOptions<OutboxWorkerOptions>>().Value", program, StringComparison.Ordinal);
    }

    private sealed class CapturingLoggerFactory(List<string> logs) : ILoggerFactory
    {
        public void AddProvider(ILoggerProvider provider) { }

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(logs);

        public void Dispose() { }
    }

    private sealed class CapturingLogger(List<string> logs) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (logs)
            {
                logs.Add(formatter(state, exception));
                if (exception is not null)
                    logs.Add(exception.ToString());
            }
        }
    }
}
