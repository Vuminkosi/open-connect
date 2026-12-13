using Microsoft.Extensions.Configuration;
using OpenConnect.Docs.Cloud;
using OpenConnect.Bootstrap;
using Npgsql;
using Xunit;

namespace OpenConnect.Docs.AssistantHost.Tests;

public sealed class GeneratedBootstrapConfigurationTests
{
    [Fact]
    public void WorkerSecretsLoadFromFilesIntoTheCorrectConsumerSettings()
    {
        var token = Path.GetTempFileName();
        var scanner = Path.GetTempFileName();
        var signing = Path.GetTempFileName();
        try
        {
            File.WriteAllText(token, "worker-token-12345");
            File.WriteAllText(scanner, "scanner-token-12345");
            File.WriteAllText(signing, new string('a', 64));
            var config = new ConfigurationManager();
            WorkerSecretConfiguration.Add(config, token, scanner, signing);
            Assert.Equal("worker-token-12345", config["OPENCONNECT_WORKER_TOKEN"]);
            Assert.Equal("scanner-token-12345", config["OpenConnect:SecurityWorker:BearerToken"]);
            Assert.Equal(new string('a', 64), config["OPENCONNECT_WORKER_SIGNING_KEY"]);
            File.WriteAllText(signing, "invalid-signing-key");
            Assert.Throws<InvalidOperationException>(() => WorkerSecretConfiguration.Add(config, token, scanner, signing));
        }
        finally { File.Delete(token); File.Delete(scanner); File.Delete(signing); }
    }

    [Fact]
    public void MinioIdentityIsLoadedOnlyFromBothProtectedFiles()
    {
        var access = Path.GetTempFileName();
        var secret = Path.GetTempFileName();
        try
        {
            File.WriteAllText(access, "application-key");
            File.WriteAllText(secret, "application-secret");
            var configuration = new ConfigurationManager();
            MinioSecretConfiguration.Add(configuration, access, secret);
            var documentAccess = configuration["OpenConnect:Storage:Minio:AccessKey"];
            MinioSecretConfiguration.AddMessaging(configuration, access, secret);
            Assert.Equal(documentAccess, configuration["OpenConnect:Storage:Minio:AccessKey"]);
            Assert.Equal(documentAccess, configuration["OpenConnect:Messaging:Attachments:Minio:AccessKey"]);
            Assert.Equal(configuration["OpenConnect:Storage:Minio:SecretKey"], configuration["OpenConnect:Messaging:Attachments:Minio:SecretKey"]);
            Assert.Throws<InvalidOperationException>(() => MinioSecretConfiguration.AddMessaging(configuration, access, null));
            Assert.Equal("application-key", configuration["OpenConnect:Storage:Minio:AccessKey"]);
            Assert.Equal("application-secret", configuration["OpenConnect:Storage:Minio:SecretKey"]);
            Assert.Throws<InvalidOperationException>(() => MinioSecretConfiguration.Add(configuration, access, null));
            File.WriteAllText(secret, "application-key");
            Assert.Throws<InvalidOperationException>(() => MinioSecretConfiguration.Add(configuration, access, secret));
        }
        finally { File.Delete(access); File.Delete(secret); }
    }

    [Fact]
    public void NatsSecretIsReadFromFileAndRequiresUncredentialedOrigin()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "safe@token:123");
            var configuration = new ConfigurationManager();
            configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["nats"] = "nats://nats:4222" });
            NatsSecretConfiguration.Add(configuration, path, "nats", "application");
            var uri = new Uri(configuration["nats"]!);
            Assert.Equal("application:safe@token:123", Uri.UnescapeDataString(uri.UserInfo));
            Assert.Equal("nats", uri.Host);
            Assert.Throws<InvalidOperationException>(() => NatsSecretConfiguration.Add(configuration, path, "nats", "application"));
            File.WriteAllText(path, "unsafe\"value");
            var invalid = Assert.Throws<InvalidOperationException>(() => NatsSecretConfiguration.Add(configuration, path, "nats", "application"));
            Assert.Equal("nats_secret_invalid", invalid.Message);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void PostgresSecretIsReadFromFileAndEscapedAsConnectionValue()
    {
        var path = Path.GetTempFileName();
        try
        {
            const string password = "legacy-'\";=credential";
            File.WriteAllText(path, password);
            var configuration = new ConfigurationManager();
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = "Host=postgres;Database=application;Username=existing"
            });
            PostgresSecretConfiguration.Add(configuration, path, "ConnectionStrings:Default");
            var value = new NpgsqlConnectionStringBuilder(configuration["ConnectionStrings:Default"]);
            Assert.Equal(password, value.Password);
            Assert.Equal("postgres", value.Host);
            Assert.Equal("application", value.Database);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void PostgresSecretRejectsInvalidFilesWithoutExposingTheirContents()
    {
        var path = Path.GetTempFileName();
        try
        {
            var configuration = new ConfigurationManager();
            configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["db"] = "Host=postgres" });
            File.WriteAllText(path, "secret\ninvalid");
            var exception = Assert.Throws<InvalidOperationException>(() => PostgresSecretConfiguration.Add(configuration, path, "db"));
            Assert.Equal("postgres_secret_invalid", exception.Message);
            Assert.Throws<InvalidOperationException>(() => PostgresSecretConfiguration.Add(configuration, "relative", "db"));
            File.WriteAllText(path, new string('x', 4097));
            Assert.Throws<InvalidOperationException>(() => PostgresSecretConfiguration.Add(configuration, path, "db"));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void GeneratedConfigurationOverridesInternalValuesWithoutReplacingUnrelatedSettings()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """{"OpenConnect":{"Cloud":{"GatewayTrust":{"Enabled":true}}}}""");
            var configuration = new ConfigurationManager();
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenConnect:Cloud:GatewayTrust:Enabled"] = "false",
                ["External:Authority"] = "https://identity.example.invalid"
            });

            GeneratedBootstrapConfiguration.Add(configuration, path);

            Assert.True(configuration.GetValue<bool>("OpenConnect:Cloud:GatewayTrust:Enabled"));
            Assert.Equal("https://identity.example.invalid", configuration["External:Authority"]);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void MissingOrRelativeGeneratedConfigurationFailsClosed()
    {
        var configuration = new ConfigurationManager();
        GeneratedBootstrapConfiguration.Add(configuration, null);
        Assert.Throws<InvalidOperationException>(() => GeneratedBootstrapConfiguration.Add(configuration, "relative.json"));
        var missing = Path.Combine(Path.GetTempPath(), $"openconnect-missing-{Guid.NewGuid():N}.json");
        Assert.Throws<FileNotFoundException>(() => GeneratedBootstrapConfiguration.Add(configuration, missing));
    }

    [Fact]
    public void MalformedGeneratedConfigurationFailsClosed()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "{ invalid json");
            var configuration = new ConfigurationManager();
            Assert.Throws<InvalidDataException>(() => GeneratedBootstrapConfiguration.Add(configuration, path));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
