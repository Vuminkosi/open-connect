using System.ClientModel;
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
using OpenConnect.Hosting.AspNetCore;
using OpenConnect.Hosting.AspNetCore.Execution;
using OpenConnect.Hosting.AspNetCore.Protection;
using OpenConnect.LiveUI.Hosting;
using OpenConnect.Persistence.EFCore.Configuration;
using OpenConnect.Persistence.EFCore.Context;
using OpenConnect.Persistence.EFCore.DependencyInjection;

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

        var signingKey = config["OpenConnect:Assistant:Identity:SigningKey"]
            ?? config["OPENCONNECT_WORKER_SIGNING_KEY"];
        if (string.IsNullOrWhiteSpace(signingKey) || IsPlaceholder(signingKey) || signingKey.Length < 16)
            throw new InvalidOperationException("Production application host requires a non-placeholder identity signing key.");

        var endpoint = config["OpenConnect:Assistant:Model:Endpoint"];
        var model = config["OpenConnect:Assistant:Model:ModelId"] ?? config["OpenConnect:Assistant:Model:Name"];
        var apiKey = config["OpenConnect:Assistant:Model:ApiKey"];
        if (string.IsNullOrWhiteSpace(model) || string.IsNullOrWhiteSpace(apiKey) || IsPlaceholder(apiKey) ||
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
        Directory.CreateDirectory(keysPath);

        builder.Services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
            options.ForwardLimit = 2;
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

        // Persistent Data Protection keys (never ephemeral in Production).
        builder.Services.AddDataProtection()
            .SetApplicationName("OpenConnect.ApplicationGateway")
            .PersistKeysToFileSystem(new DirectoryInfo(keysPath));

        // Durable EF Core persistence registered BEFORE task execution so EF stores are authoritative.
        builder.Services.AddDbContext<OpenConnectDbContext>(options =>
        {
            if (configureDb is not null)
                configureDb(options);
            else
                options.UseNpgsql(connectionString);
        });
        builder.Services.AddOpenConnectEntityFramework<OpenConnectDbContext>(options =>
        {
            options.Consistency = OpenConnectPersistenceConsistency.DurableSingleDatabase;
            options.Migrations = OpenConnectMigrationMode.Manual;
            options.ValidateSchema = OpenConnectSchemaValidationMode.None;
        });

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
        optionsBuilder.UseNpgsql(connectionString);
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
}
