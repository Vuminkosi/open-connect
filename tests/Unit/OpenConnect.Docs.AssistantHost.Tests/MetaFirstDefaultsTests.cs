using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using OpenConnect.Core;
using OpenConnect.Core.Configuration;
using Xunit;

namespace OpenConnect.Docs.AssistantHost.Tests;

public sealed class MetaFirstDefaultsTests
{
    private const string ValidSigningKey = "K9v2mP7qR4xL8nW3zB6tY1cF9pQ2aH8s";

    [Fact]
    public void ResolveReasoningModelConfig_DefaultsToMetaMuseSparkContributorAndHttpsEndpoint()
    {
        var keyFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(keyFile, "meta-secret-key-9876543210\n");
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["OpenConnect:Assistant:Model:ApiKeyFile"] = keyFile
                })
                .Build();

            var resolved = ProductionHostRegistration.ResolveReasoningModelConfig(config);
            Assert.Equal("muse-spark-1.3-contributor", resolved.ModelId);
            Assert.Equal(new Uri("https://api.meta.ai/v1"), resolved.Endpoint);
            Assert.Equal("meta-secret-key-9876543210", resolved.ApiKey);
        }
        finally
        {
            File.Delete(keyFile);
        }
    }

    [Fact]
    public void ResolveReasoningModelConfig_SupportsCanonicalOpenConnectEnvAliases()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenConnect:ApiUrl"] = "https://api.meta.ai/v1",
                ["OpenConnect:ReasoningModel"] = "muse-spark-1.3-contributor",
                ["OpenConnect:ApiKey"] = "meta-alias-key-1234567890"
            })
            .Build();

        var resolved = ProductionHostRegistration.ResolveReasoningModelConfig(config);
        Assert.Equal("muse-spark-1.3-contributor", resolved.ModelId);
        Assert.Equal(new Uri("https://api.meta.ai/v1"), resolved.Endpoint);
        Assert.Equal("meta-alias-key-1234567890", resolved.ApiKey);
    }

    [Fact]
    public void ResolveVoicePipelineConfig_DefaultsToMetaMuseVoiceTranscribeAndSeparatesRealtimeFromBatch()
    {
        var defaultConfig = new ConfigurationBuilder().Build();
        var defaults = ProductionHostRegistration.ResolveVoicePipelineConfig(defaultConfig);

        Assert.Equal("muse-voice-transcribe-1.0", defaults.RealtimeTranscriptionModelId);
        Assert.Equal(new Uri("wss://api.meta.ai/v1/asr/realtime"), defaults.RealtimeWebSocketEndpoint);
        Assert.Equal("muse-voice-transcribe-1.0", defaults.BatchTranscriptionModelId);
        Assert.Equal(new Uri("https://api.meta.ai/v1/asr/transcribe"), defaults.BatchTranscriptionEndpoint);
        Assert.Equal("en", defaults.Language);
        Assert.Equal("ENDPOINTING", defaults.AsrMode);
        Assert.Equal("muse-spark-1.3-contributor", defaults.ReasoningModelId);

        var separatedConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenConnect:ASR_MODEL"] = "muse-voice-transcribe-1.0",
                ["OpenConnect:ASR_WSS"] = "wss://api.meta.ai/v1/asr/realtime",
                ["OpenConnect:Asr:Language"] = "en",
                ["OpenConnect:ASRMode"] = "DIARIZATION",
                ["OpenConnect:TranscriptionModel"] = "muse-voice-transcribe-batch-1.0",
                ["OpenConnect:TranscriptionApiUrl"] = "https://api.meta.ai/v1/asr/transcribe"
            })
            .Build();

        var separated = ProductionHostRegistration.ResolveVoicePipelineConfig(separatedConfig);
        Assert.Equal("muse-voice-transcribe-1.0", separated.RealtimeTranscriptionModelId);
        Assert.Equal("muse-voice-transcribe-batch-1.0", separated.BatchTranscriptionModelId);
        Assert.Equal("DIARIZATION", separated.AsrMode);
    }

    [Fact]
    public void ResolveVoicePipelineConfig_RejectsInvalidAsrMode()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenConnect:ASRMode"] = "INVALID_MODE"
            })
            .Build();

        Assert.Throws<InvalidOperationException>(() => ProductionHostRegistration.ResolveVoicePipelineConfig(config));
    }

    [Fact]
    public void ConfigureProductionServices_WiresMetaFirstDefaultsAndSileroVoicePipeline()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"oc-meta-defaults-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var dbPath = Path.Combine(tempDir, "app.db");
            var keysPath = Path.Combine(tempDir, "keys");
            var apiKeyPath = Path.Combine(tempDir, "meta-api-key");
            File.WriteAllText(apiKeyPath, "meta-prod-key-9876543210\n");

            var certPath = Path.Combine(tempDir, "protection.pfx");
            var passwordPath = Path.Combine(tempDir, "protection.password");
            const string password = "test-cert-password";
            using (var rsa = RSA.Create(2048))
            {
                var req = new CertificateRequest("CN=OpenConnect Meta Test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
                File.WriteAllBytes(certPath, cert.Export(X509ContentType.Pfx, password));
                File.WriteAllText(passwordPath, password);
            }

            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
            builder.Configuration.Sources.Clear();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = $"Data Source={dbPath}",
                ["OpenConnect:Assistant:DataProtectionKeysPath"] = keysPath,
                ["OpenConnect:Assistant:DataProtectionCertificatePath"] = certPath,
                ["OpenConnect:Assistant:DataProtectionCertificatePasswordFile"] = passwordPath,
                ["OpenConnect:Assistant:Identity:SigningKey"] = ValidSigningKey,
                ["OpenConnect:Assistant:Model:ApiKeyFile"] = apiKeyPath
            });

            ProductionHostRegistration.ConfigureProductionServices(builder, options => options.UseSqlite($"Data Source={dbPath}"));
            using var app = builder.Build();

            var reasoning = app.Services.GetRequiredService<MetaReasoningModelConfig>();
            Assert.Equal("muse-spark-1.3-contributor", reasoning.ModelId);
            Assert.Equal(new Uri("https://api.meta.ai/v1"), reasoning.Endpoint);

            var voicePipeline = app.Services.GetRequiredService<MetaVoicePipelineConfig>();
            Assert.Equal("muse-voice-transcribe-1.0", voicePipeline.RealtimeTranscriptionModelId);
            Assert.Equal("muse-spark-1.3-contributor", voicePipeline.ReasoningModelId);

            var voiceOptions = app.Services.GetRequiredService<IOptions<OpenConnectVoiceOptions>>().Value;
            Assert.True(voiceOptions.EnableLiveTranscription);
            Assert.True(voiceOptions.EnableContinuousConversation);
            Assert.True(voiceOptions.EnableStreamingSpeechOutput);
            Assert.Equal(VadEngine.SileroOnnx, voiceOptions.Vad.ServerEngine);
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
