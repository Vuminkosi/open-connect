using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenConnect.Docs.AssistantHost.Execution;
using OpenConnect.Docs.AssistantHost.Voice;
using OpenConnect.Hosting.AspNetCore.Execution;
using Xunit;

namespace OpenConnect.Docs.AssistantHost.Tests;

// Regression coverage for the production gateway registration. CloudGatewayTransport has an
// internal constructor, so registering it by implementation type made DI activation fail with
// "A suitable constructor ... could not be located" and /health/ready silently reported
// reasoning_unavailable. The registration must stay factory-based.
public sealed class ProductionCloudGatewayActivationTests
{
    private const string ValidSigningKey = "K9v2mP7qR4xL8nW3zB6tY1cF9pQ2aH8s";

    [Fact]
    public void ProductionHost_ActivatesCloudGatewayTransportForReasoningReadiness()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"oc-gateway-activation-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var certificatePath = Path.Combine(directory, "protection.pfx");
            var passwordPath = Path.Combine(directory, "protection-password");
            CreateTestCertificate(directory, certificatePath, passwordPath);

            var builder = CreateProductionBuilder(directory, certificatePath, passwordPath);
            // Program.cs registers the worker mTLS transport before the production host.
            builder.Configuration["Workers:MutualTls:Enabled"] = "true";
            builder.Configuration["Workers:MutualTls:ClientCertificatePath"] = Path.Combine(directory, "worker-client.crt");
            builder.Configuration["Workers:MutualTls:ClientKeyPath"] = Path.Combine(directory, "worker-client.key");
            builder.Configuration["Workers:MutualTls:ServerCaPath"] = Path.Combine(directory, "worker-ca.crt");
            VoiceReadinessRegistration.AddVoiceReadiness(builder.Services, builder.Configuration);
            builder.Configuration["OpenConnect:Cloud:GatewayOrigin"] = "https://cloud-gateway:8447/";
            ProductionHostRegistration.ConfigureProductionServices(
                builder, options => options.UseSqlite($"Data Source={Path.Combine(directory, "app.db")}"));

            using var app = builder.Build();
            using var scope = app.Services.CreateScope();

            // On HEAD this threw: type-based activation cannot see the internal constructor.
            var transport = scope.ServiceProvider.GetRequiredService<CloudGatewayTransport>();
            Assert.Equal(new Uri("https://cloud-gateway:8447/"), transport.Client.BaseAddress);
            Assert.Same(transport, app.Services.GetRequiredService<CloudGatewayTransport>());
            Assert.IsType<CloudTaskChatProvider>(
                scope.ServiceProvider.GetRequiredService<IDocumentationTaskChatProvider>());
        }
        finally
        {
            TryDeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task ReasoningReadiness_LogsProbeFailureAndStaysFailClosed()
    {
        var logger = new CapturingLogger<CloudTaskChatProvider>();
        var provider = new CloudTaskChatProvider(
            () => throw new InvalidOperationException("Credentials are not used by the readiness probe."),
            () => throw new InvalidOperationException("Gateway transport activation failed."),
            new MetaReasoningModelConfig(new Uri("https://models.openconnect.internal/v1"), "tool-model-v1"),
            TimeProvider.System,
            logger);

        Assert.False(await provider.IsReadyAsync(CancellationToken.None));

        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains("readiness probe failed", entry.Message, StringComparison.Ordinal);
        Assert.IsType<InvalidOperationException>(entry.Exception);
    }

    private static WebApplicationBuilder CreateProductionBuilder(
        string directory, string certificatePath, string passwordPath)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Production
        });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Default"] = $"Data Source={Path.Combine(directory, "app.db")}",
            ["OpenConnect:Assistant:DataProtectionKeysPath"] = Path.Combine(directory, "keys"),
            ["OpenConnect:Assistant:DataProtectionCertificatePath"] = certificatePath,
            ["OpenConnect:Assistant:DataProtectionCertificatePasswordFile"] = passwordPath,
            ["OpenConnect:Assistant:Identity:SigningKey"] = ValidSigningKey,
            ["OpenConnect:Assistant:Model:Endpoint"] = "https://models.openconnect.internal/v1",
            ["OpenConnect:Assistant:Model:ModelId"] = "tool-model-v1",
        });
        return builder;
    }

    private static void CreateTestCertificate(string directory, string certificatePath, string passwordPath)
    {
        const string password = "temporary-key-protection-password";
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=OpenConnect Test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        File.WriteAllBytes(certificatePath, certificate.Export(X509ContentType.Pfx, password));
        File.WriteAllText(passwordPath, password);
        var pem = certificate.ExportCertificatePem();
        File.WriteAllText(Path.Combine(directory, "worker-client.crt"), pem);
        File.WriteAllText(Path.Combine(directory, "worker-ca.crt"), pem);
        using var key = certificate.GetRSAPrivateKey()!;
        File.WriteAllText(Path.Combine(directory, "worker-client.key"), key.ExportPkcs8PrivateKeyPem());
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch { /* SQLite file handles on Windows may linger briefly during test teardown. */ }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception), exception));
    }
}
