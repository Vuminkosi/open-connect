using System.ClientModel;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Chat;
using OpenConnect.Agents.Execution;
using OpenConnect.Agents.Templates;
using OpenConnect.Core;
using OpenConnect.Docs.AssistantHost.Execution;
using OpenConnect.Docs.AssistantHost.Identity;
using OpenConnect.Docs.AssistantHost.Sessions;
using OpenConnect.Docs.Cloud;
using OpenConnect.Hosting.AspNetCore;
using OpenConnect.Hosting.AspNetCore.Execution;
using OpenConnect.Hosting.AspNetCore.Protection;
using OpenConnect.LiveUI.Hosting;
using OpenConnect.Persistence.EFCore.Configuration;
using OpenConnect.Persistence.EFCore.Context;
using OpenConnect.Persistence.EFCore.DependencyInjection;
using OpenConnect.Persistence.EFCore.Messaging;

namespace OpenConnect.Docs.AssistantHost;

internal static class ProductionHostRegistration
{
    public static void ConfigureProductionServices(
        WebApplicationBuilder builder,
        Action<DbContextOptionsBuilder>? configureDb = null)
    {
        var config = builder.Configuration;
        var connectionString = config.GetConnectionString("Default");
        if (configureDb is null && (string.IsNullOrWhiteSpace(connectionString) || IsPlaceholder(connectionString)))
            throw new InvalidOperationException("Production application host requires a durable ConnectionStrings:Default database connection.");

        var signingKeyPath = config["OpenConnect:Assistant:Identity:SigningKeyFile"];
        var signingKey = string.IsNullOrWhiteSpace(signingKeyPath)
            ? config["OpenConnect:Assistant:Identity:SigningKey"]
            : File.ReadAllText(signingKeyPath).Trim();
        var workerSigningKey = config["OPENCONNECT_WORKER_SIGNING_KEY"];
        if (string.IsNullOrWhiteSpace(signingKey) || IsPlaceholder(signingKey) ||
            System.Text.Encoding.UTF8.GetByteCount(signingKey) < 32 ||
            (!string.IsNullOrWhiteSpace(workerSigningKey) && string.Equals(signingKey, workerSigningKey, StringComparison.Ordinal)))
            throw new InvalidOperationException("Production application host requires a separate non-placeholder identity signing key of at least 32 bytes.");

        var endpoint = config["OpenConnect:Assistant:Model:Endpoint"];
        var model = config["OpenConnect:Assistant:Model:ModelId"] ?? config["OpenConnect:Assistant:Model:Name"];
        var apiKeyPath = config["OpenConnect:Assistant:Model:ApiKeyFile"];
        var apiKey = string.IsNullOrWhiteSpace(apiKeyPath)
            ? config["OpenConnect:Assistant:Model:ApiKey"]
            : File.ReadAllText(apiKeyPath).TrimEnd('\r', '\n');
        if (string.IsNullOrWhiteSpace(model) || string.IsNullOrWhiteSpace(apiKey) || IsPlaceholder(apiKey) ||
            apiKey.Any(char.IsWhiteSpace) || apiKey.Any(char.IsControl) ||
            !Uri.TryCreate(endpoint, UriKind.Absolute, out var modelEndpoint) ||
            modelEndpoint.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(modelEndpoint.UserInfo) ||
            !string.IsNullOrEmpty(modelEndpoint.Query) ||
            !string.IsNullOrEmpty(modelEndpoint.Fragment))
        {
            throw new InvalidOperationException("Production application host requires an HTTPS tool-capable reasoning model endpoint, model ID, and API key.");
        }

        var keysPath = config["OpenConnect:Assistant:DataProtectionKeysPath"]
            ?? "/home/app/.aspnet/DataProtection-Keys";
        if (string.IsNullOrWhiteSpace(keysPath))
            throw new InvalidOperationException("Production application host requires a persistent DataProtectionKeysPath.");
        var certificatePath = config["OpenConnect:Assistant:DataProtectionCertificatePath"];
        var passwordPath = config["OpenConnect:Assistant:DataProtectionCertificatePasswordFile"];
        if (string.IsNullOrWhiteSpace(certificatePath) || string.IsNullOrWhiteSpace(passwordPath))
            throw new InvalidOperationException("Production application host requires a key protection certificate and password file.");
        var protectionCertificate = LoadProtectionCertificate(certificatePath, passwordPath, requireCurrent: true);
        var decryptionCertificates = new List<X509Certificate2> { protectionCertificate };
        var previousDirectory = config["OpenConnect:Assistant:DataProtectionPreviousCertificatesPath"];
        if (!string.IsNullOrWhiteSpace(previousDirectory))
        {
            try
            {
                var previousFiles = Directory.GetFiles(previousDirectory, "*.pfx");
                if (previousFiles.Length == 0)
                    throw new InvalidOperationException("No previous certificates were found.");
                foreach (var previousFile in previousFiles)
                    decryptionCertificates.Add(LoadProtectionCertificate(previousFile, previousFile + ".password", requireCurrent: false));
            }
            catch
            {
                foreach (var certificate in decryptionCertificates) certificate.Dispose();
                throw;
            }
        }
        Directory.CreateDirectory(keysPath);

        builder.Services.Configure<ForwardedHeadersOptions>(options =>
        {
            CloudForwardedHeaders.Configure(options, config["OpenConnect:Assistant:Forwarding:TrustedProxyAddress"],
                config["OpenConnect:Assistant:Forwarding:PublicHost"]);
        });

        builder.Services.AddSingleton<TimeProvider>(TimeProvider.System);
        builder.Services.AddSingleton<IIdentityRevocationStore, InMemoryIdentityRevocationStore>();
        builder.Services.AddSingleton(sp => new ProductionIdentityExchange(
            signingKey,
            sp.GetRequiredService<IIdentityRevocationStore>(),
            sp.GetRequiredService<TimeProvider>()));

        builder.Services.AddAuthentication(ProductionAuthenticationHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, ProductionAuthenticationHandler>(
                ProductionAuthenticationHandler.SchemeName, _ => { });
        builder.Services.AddAuthorization();

        builder.Services.AddSingleton(protectionCertificate);
        // Persistent keys are encrypted with a separately mounted private certificate.
        builder.Services.AddDataProtection()
            .SetApplicationName("OpenConnect.ApplicationGateway")
            .PersistKeysToFileSystem(new DirectoryInfo(keysPath))
            .ProtectKeysWithCertificate(protectionCertificate)
            .UnprotectKeysWithAnyCertificate(decryptionCertificates.ToArray());

        // Durable EF Core persistence registered BEFORE task execution so EF stores are authoritative.
        builder.Services.AddDbContext<OpenConnectDbContext>(options =>
        {
            if (configureDb is not null)
                configureDb(options);
            else
                options.UseNpgsql(connectionString, npgsql => npgsql.MigrationsAssembly(typeof(ProductionHostRegistration).Assembly.FullName));
        });
        builder.Services.AddOpenConnectEntityFramework<OpenConnectDbContext>(options =>
        {
            options.Consistency = OpenConnectPersistenceConsistency.DurableSingleDatabase;
            options.Migrations = OpenConnectMigrationMode.Manual;
            options.ValidateSchema = OpenConnectSchemaValidationMode.None;
        });
        builder.Services.AddOpenConnectMessagingPersistence<OpenConnectDbContext>();

        builder.Services.AddOpenConnect(options => options.Privacy.Enabled = true);
        builder.Services.AddOpenConnectAgent("documentation-assistant");
        builder.Services.AddOpenConnectTaskExecution(options => { options.Capacity = 64; options.MaxRetainedTasks = 4096; });
        builder.Services.AddSingleton<IHostTaskExecutionAuthorizer, DocumentationTaskAuthorizer>();
        builder.Services.AddOpenConnectNativeAgentSessionProtection();
        // Single-replica turn gate; EF Core EfNativeAgentSessionStore handles durable CAS persistence.
        builder.Services.AddSingleton<INativeSessionTurnGate, LocalNativeTurnGate>();
        // Scoped because DocumentationExecutionInputsFactory consumes scoped INativeAgentSessionStore.
        builder.Services.AddScoped<ILiveUIHostExecutionInputsFactory, DocumentationExecutionInputsFactory>();
        builder.Services.AddSingleton<IChatClient>(_ => new ChatClient(model, new ApiKeyCredential(apiKey),
            new OpenAIClientOptions { Endpoint = modelEndpoint }).AsIChatClient());
        builder.Services.AddOpenConnectLiveUIHostExecution();
    }

    public static async Task<int> RunMigrationsOnlyAsync(WebApplicationBuilder builder, CancellationToken cancellationToken = default)
    {
        var connectionString = builder.Configuration.GetConnectionString("Default");
        if (string.IsNullOrWhiteSpace(connectionString) || IsPlaceholder(connectionString))
            throw new InvalidOperationException("--migrate-only requires a valid ConnectionStrings:Default.");

        var optionsBuilder = new DbContextOptionsBuilder<OpenConnectDbContext>();
        optionsBuilder.UseNpgsql(connectionString, npgsql => npgsql.MigrationsAssembly(typeof(ProductionHostRegistration).Assembly.FullName));
        await using var db = new OpenConnectDbContext(optionsBuilder.Options);
        var migrations = db.Database.GetMigrations();
        if (!migrations.Any())
            throw new InvalidOperationException("Application database migrations are unavailable; refusing to create an unmanaged schema.");
        await db.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
        return 0;
    }

    private static bool IsPlaceholder(string value)
    {
        var lc = value.ToLowerInvariant();
        return lc.Contains("changeme", StringComparison.Ordinal) ||
               lc.Contains("placeholder", StringComparison.Ordinal) ||
               lc.Contains("dev_password", StringComparison.Ordinal) ||
               lc.Contains("do-not-use", StringComparison.Ordinal);
    }

    private static X509Certificate2 LoadProtectionCertificate(string certificatePath, string passwordPath, bool requireCurrent)
    {
        try
        {
            var password = File.ReadAllText(passwordPath).TrimEnd('\r', '\n');
            if (string.IsNullOrWhiteSpace(password) || IsPlaceholder(password))
                throw new InvalidOperationException("Invalid certificate password.");
            var certificate = X509CertificateLoader.LoadPkcs12FromFile(certificatePath, password, X509KeyStorageFlags.EphemeralKeySet);
            using var key = certificate.GetRSAPrivateKey();
            if (key is null || key.KeySize < 2048 || (requireCurrent &&
                (DateTime.UtcNow < certificate.NotBefore.ToUniversalTime() || DateTime.UtcNow >= certificate.NotAfter.ToUniversalTime())))
            {
                certificate.Dispose();
                throw new InvalidOperationException("Invalid key protection certificate.");
            }
            return certificate;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException or InvalidOperationException)
        {
            throw new InvalidOperationException("Production application host key protection certificate is unavailable or invalid.", exception);
        }
    }
}
