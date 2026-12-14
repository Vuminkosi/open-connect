using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Agents.Execution;
using OpenConnect.Agents.Templates;
using OpenConnect.Core;
using OpenConnect.Core.Configuration;
using OpenConnect.Core.Messaging;
using OpenConnect.Docs.AssistantHost.Execution;
using OpenConnect.Docs.AssistantHost.Identity;
using OpenConnect.Docs.AssistantHost.Sessions;
using OpenConnect.Docs.Cloud;
using OpenConnect.Hosting.AspNetCore;
using OpenConnect.Hosting.AspNetCore.Execution;
using OpenConnect.Hosting.AspNetCore.Messaging;
using OpenConnect.Hosting.AspNetCore.Protection;
using OpenConnect.LiveUI.Hosting;
using OpenConnect.Persistence.EFCore.Configuration;
using OpenConnect.Persistence.EFCore.Context;
using OpenConnect.Persistence.EFCore.DependencyInjection;
using OpenConnect.Persistence.EFCore.Messaging;
using OpenConnect.Privacy.Policy;

namespace OpenConnect.Docs.AssistantHost;

/// <summary>Resolved Meta-first reasoning model configuration for the production host.</summary>
internal sealed record MetaReasoningModelConfig(
    Uri Endpoint,
    string ModelId);

/// <summary>Resolved Meta-first realtime &amp; batch voice pipeline configuration.</summary>
internal sealed record MetaVoicePipelineConfig(
    string RealtimeTranscriptionModelId,
    Uri RealtimeWebSocketEndpoint,
    string BatchTranscriptionModelId,
    Uri BatchTranscriptionEndpoint,
    string Language,
    string AsrMode,
    string ReasoningModelId);

internal static class ProductionHostRegistration
{
    internal const string DefaultReasoningModelId = ContributorModeModels.DefaultInferenceModelId;
    internal const string DefaultReasoningEndpoint = ContributorModeModels.DefaultInferenceEndpoint;
    internal const string DefaultTranscriptionModelId = ContributorModeModels.DefaultTranscriptionModelId;
    internal const string DefaultTranscriptionRealtimeEndpoint = ContributorModeModels.DefaultTranscriptionRealtimeEndpoint;
    internal const string DefaultTranscriptionBatchEndpoint = "https://api.meta.ai/v1/asr/transcribe";
    internal const string DefaultAsrLanguage = "en";
    internal const string DefaultAsrMode = "ENDPOINTING";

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
        var replayKeyPath = config["OpenConnect:Messaging:ReplayCursorKeyFile"];
        var replayKeyRequired = !string.IsNullOrWhiteSpace(replayKeyPath);
        if (string.IsNullOrWhiteSpace(replayKeyPath) && !string.IsNullOrWhiteSpace(signingKeyPath))
            replayKeyPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(signingKeyPath))!, "replay-cursor-key");
        var replayKey = LoadReplayCursorKey(replayKeyPath, replayKeyRequired);

        var reasoningConfig = ResolveReasoningModelConfig(config);
        var voicePipelineConfig = ResolveVoicePipelineConfig(config, reasoningConfig.ModelId);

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
                foreach (var certificate in decryptionCertificates)
                    certificate.Dispose();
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
        builder.Services.AddSingleton<IIdentityRevocationStore, EfIdentityRevocationStore>();
        builder.Services.AddSingleton(sp => new ProductionIdentityExchange(
            signingKey,
            sp.GetRequiredService<IIdentityRevocationStore>(),
            sp.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton<CloudAuthorityTransport>();
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddSingleton(services =>
        {
            var hub = new MessagingRealtimeHub(services.GetRequiredService<Microsoft.Extensions.Options.IOptions<MessagingHostingOptions>>());
            hub.SetDeliveryAvailable(false);
            return hub;
        });
        builder.Services.AddOpenConnectMessagingHosting();
        builder.Services.AddSingleton<ProductionMessagingNatsBridge>();
        builder.Services.AddHostedService(services => services.GetRequiredService<ProductionMessagingNatsBridge>());
        builder.Services.AddScoped<OpenConnect.Abstractions.Messaging.IDeviceEnrollmentAuthorizer, ProductionDeviceEnrollmentAuthorizer>();
        builder.Services.AddScoped<IMessagingAuthorizer, ProductionMessagingAuthorizer>();
        builder.Services.AddScoped<IMessagingRecipientResolver, ProductionMessagingRecipientResolver>();
        builder.Services.AddScoped<IMessagingCoordinator, ConversationCoordinator>();
        builder.Services.AddScoped<IMessagingRealtimeCredentialValidator, ProductionMessagingRealtimeCredentialValidator>();
        builder.Services.AddScoped<IMessagingKeyPackageStore, ProductionMessagingKeyPackageStore>();
        builder.Services.AddScoped<IMessagingPushRegistrationStore, ProductionMessagingPushRegistrationStore>();
        builder.Services.AddScoped<IMessagingEventReplayStore, ProductionMessagingHistoryStore>();
        builder.Services.AddScoped<IMessagingAttachmentReservationStore, ProductionAttachmentReservationStore>();
        builder.Services.AddSingleton(services => new ProductionAttachmentTransport(config, services.GetRequiredService<SecurityWorkerMtlsTransport>()));
        builder.Services.AddScoped<IMessagingAttachmentStore>(services =>
        {
            var storage = services.GetRequiredService<ProductionAttachmentTransport>();
            return new ProductionAttachmentStore(services.GetRequiredService<OpenConnectDbContext>(),
                services.GetRequiredService<IHttpContextAccessor>(), storage.Store, storage.Writer, services.GetRequiredService<TimeProvider>());
        });
        builder.Services.AddSingleton<IMessagingWorkerClient>(services => ProductionMessagingWorkerTransport.Create(
            config, services.GetRequiredService<SecurityWorkerMtlsTransport>(), services.GetRequiredService<TimeProvider>()));
        builder.Services.AddScoped<IProductionDeviceStateReader, ProductionDeviceStateReader>();
        builder.Services.AddScoped(services => new CloudDelegatedCredentialClient(
            services.GetRequiredService<CloudAuthorityTransport>().Client,
            services.GetRequiredService<TimeProvider>()));
        builder.Services.AddScoped(services => new CloudProductionGrantAuthority(
            services.GetRequiredService<CloudAuthorityTransport>().Client,
            services.GetRequiredService<OpenConnect.Abstractions.Persistence.ISessionStore>(),
            services.GetRequiredService<TimeProvider>(), services.GetRequiredService<IProductionDeviceStateReader>()));
        builder.Services.AddScoped<IProductionGrantAuthority>(services => services.GetRequiredService<CloudProductionGrantAuthority>());
        builder.Services.AddScoped(services => new CloudDeviceGrantClient(
            services.GetRequiredService<CloudAuthorityTransport>().Client,
            services.GetRequiredService<ProductionIdentityExchange>(),
            services.GetRequiredService<CloudProductionGrantAuthority>(),
            services.GetRequiredService<TimeProvider>()));
        builder.Services.AddScoped<IMobileTokenIssuer, ProductionMobileTokenIssuer>();
        builder.Services.AddSingleton<IMessagingCryptoProvider, MessagingCryptoEnvelopeService>();
        builder.Services.AddScoped<DeviceEnrollmentCoordinator>();
        builder.Services.AddScoped<IDeviceEnrollmentCoordinator, ProductionAtomicEnrollmentCoordinator>();
        builder.Services.Configure<MessagingHostingOptions>(config.GetSection("OpenConnect:Messaging"));
        builder.Services.PostConfigure<MessagingHostingOptions>(options =>
        {
            // Security-critical messaging settings are applied after configuration binding so that
            // environment configuration cannot relax them. Enabling messaging requires the complete
            // messaging service set, including the composite event replay store, which is intentionally
            // not registered in this host yet; /health/ready reports messaging_services_unavailable until
            // it is. Messaging therefore stays at the library default (disabled) and only
            // OpenConnect__Messaging__Enabled=true opts in.
            options.UseAuthenticatedApplicationId = true;
            options.RequireRealtimeCredentialValidation = true;
            options.CursorSigningKey = replayKey;
        });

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

        builder.Services.AddOpenConnect(options =>
        {
            options.Privacy.Enabled = true;
        });
        builder.Services.Configure<OpenConnectVoiceOptions>(voice =>
        {
            // Default realtime voice pipeline:
            // Microphone -> Silero VAD -> Muse Voice Transcribe -> MAF -> Muse Spark 1.3 Contributor -> incremental Kokoro synthesis -> client playback.
            voice.EnableLiveTranscription = true;
            voice.EnableContinuousConversation = true;
            voice.EnableStreamingSpeechOutput = true;
            voice.Vad.ServerEngine = VadEngine.SileroOnnx;
        });
        builder.Services.Configure<ContributorModeAuthorizationOptions>(options =>
        {
            if (config.GetValue<bool>("OpenConnect:Privacy:ContributorModeAuthorized"))
            {
                options.ContributorModeAuthorized = true;
            }
            var allowedTenants = config.GetSection("OpenConnect:Privacy:AuthorizedContributorTenants").Get<string[]>();
            if (allowedTenants is { Length: > 0 })
            {
                foreach (var tenant in allowedTenants)
                {
                    if (!string.IsNullOrWhiteSpace(tenant))
                    {
                        options.AuthorizedTenantIds.Add(tenant.Trim());
                    }
                }
            }
        });
        builder.Services.AddSingleton(reasoningConfig);
        builder.Services.AddSingleton(voicePipelineConfig);
        builder.Services.AddOpenConnectAgent("documentation-assistant");
        builder.Services.AddOpenConnectTaskExecution(options => { options.Capacity = 64; options.MaxRetainedTasks = 4096; });
        builder.Services.AddSingleton<IHostTaskExecutionAuthorizer, ProductionTaskAuthorizer>();
        builder.Services.AddOpenConnectNativeAgentSessionProtection();
        // Single-replica turn gate; EF Core EfNativeAgentSessionStore handles durable CAS persistence.
        builder.Services.AddSingleton<INativeSessionTurnGate, LocalNativeTurnGate>();
        // Scoped because DocumentationExecutionInputsFactory consumes scoped INativeAgentSessionStore.
        builder.Services.AddScoped<ILiveUIHostExecutionInputsFactory, DocumentationExecutionInputsFactory>();
        // CloudGatewayTransport keeps its constructor internal so the gateway client cannot be
        // constructed ad hoc. Type-based activation only considers public constructors, so the
        // singleton must be built through a factory or readiness fails to activate it.
        builder.Services.AddSingleton(services => new CloudGatewayTransport(
            config, services.GetRequiredService<SecurityWorkerMtlsTransport>()));
        builder.Services.AddScoped<IDocumentationTaskChatProvider>(services => new CloudTaskChatProvider(
            () => services.GetRequiredService<CloudDelegatedCredentialClient>(), () => services.GetRequiredService<CloudGatewayTransport>().Client,
            services.GetRequiredService<MetaReasoningModelConfig>(), services.GetRequiredService<TimeProvider>(),
            services.GetRequiredService<ILogger<CloudTaskChatProvider>>()));
        builder.Services.AddOpenConnectLiveUIHostExecution();
    }

    internal static MetaReasoningModelConfig ResolveReasoningModelConfig(IConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var endpointRaw = FirstNonEmpty(
            config["OpenConnect:Assistant:Model:Endpoint"],
            config["OpenConnect:ApiUrl"],
            DefaultReasoningEndpoint);
        var model = FirstNonEmpty(
            config["OpenConnect:Assistant:Model:ModelId"],
            config["OpenConnect:Assistant:Model:Name"],
            config["OpenConnect:ReasoningModel"],
            DefaultReasoningModelId);

        if (string.IsNullOrWhiteSpace(model) || model.Any(char.IsControl) ||
            !Uri.TryCreate(endpointRaw, UriKind.Absolute, out var modelEndpoint) ||
            modelEndpoint.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(modelEndpoint.UserInfo) ||
            !string.IsNullOrEmpty(modelEndpoint.Query) ||
            !string.IsNullOrEmpty(modelEndpoint.Fragment))
        {
            throw new InvalidOperationException("Production application host requires an HTTPS reasoning model endpoint and model ID.");
        }

        return new MetaReasoningModelConfig(modelEndpoint, model);
    }

    internal static MetaVoicePipelineConfig ResolveVoicePipelineConfig(IConfiguration config, string? reasoningModelId = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        // Realtime Speak (live duplex conversation) binds to ASR_WSS, ASR_MODEL, Asr:Language, and ASRMode.
        var realtimeTranscriptionModel = FirstNonEmpty(
            config["OpenConnect:ASR_MODEL"],
            config["Workers:Transcription:ModelId"],
            DefaultTranscriptionModelId)!;

        var realtimeRaw = FirstNonEmpty(
            config["OpenConnect:ASR_WSS"],
            DefaultTranscriptionRealtimeEndpoint)!;
        if (!Uri.TryCreate(realtimeRaw, UriKind.Absolute, out var realtimeEndpoint) ||
            (realtimeEndpoint.Scheme != "wss" && realtimeEndpoint.Scheme != "ws") ||
            !string.IsNullOrEmpty(realtimeEndpoint.UserInfo))
        {
            throw new InvalidOperationException("Production application host requires a valid WebSocket URL for OpenConnect:ASR_WSS.");
        }

        // Voice-Only / Batch Multipart Transcription binds to TranscriptionApiUrl / ASR_Transcription:URL and TranscriptionModel / VoiceModel.
        var batchTranscriptionModel = FirstNonEmpty(
            config["OpenConnect:TranscriptionModel"],
            config["OpenConnect:VoiceModel"],
            config["OpenConnect:ASR_MODEL"],
            DefaultTranscriptionModelId)!;

        var batchRaw = FirstNonEmpty(
            config["OpenConnect:TranscriptionApiUrl"],
            config["OpenConnect:ASR_Transcription:URL"],
            DefaultTranscriptionBatchEndpoint)!;
        if (!Uri.TryCreate(batchRaw, UriKind.Absolute, out var batchEndpoint) ||
            batchEndpoint.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(batchEndpoint.UserInfo) ||
            !string.IsNullOrEmpty(batchEndpoint.Query) ||
            !string.IsNullOrEmpty(batchEndpoint.Fragment))
        {
            throw new InvalidOperationException("Production application host requires an HTTPS URL for OpenConnect:TranscriptionApiUrl / OpenConnect:ASR_Transcription:URL.");
        }

        var language = FirstNonEmpty(config["OpenConnect:Asr:Language"], DefaultAsrLanguage)!;
        var rawMode = FirstNonEmpty(config["OpenConnect:ASRMode"], DefaultAsrMode)!.ToUpperInvariant();
        var asrMode = rawMode switch
        {
            "ENDPOINTING" or "PUSH_TO_TALK" or "DIARIZATION" => rawMode,
            _ => throw new InvalidOperationException("OpenConnect:ASRMode must be one of ENDPOINTING, PUSH_TO_TALK, or DIARIZATION.")
        };

        var effectiveReasoningModel = FirstNonEmpty(
            reasoningModelId,
            config["OpenConnect:Assistant:Model:ModelId"],
            config["OpenConnect:Assistant:Model:Name"],
            config["OpenConnect:ReasoningModel"],
            DefaultReasoningModelId)!;

        return new MetaVoicePipelineConfig(
            RealtimeTranscriptionModelId: realtimeTranscriptionModel,
            RealtimeWebSocketEndpoint: realtimeEndpoint,
            BatchTranscriptionModelId: batchTranscriptionModel,
            BatchTranscriptionEndpoint: batchEndpoint,
            Language: language,
            AsrMode: asrMode,
            ReasoningModelId: effectiveReasoningModel);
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

    private static string? FirstNonEmpty(params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                return candidate.Trim();
            }
        }

        return null;
    }

    internal static byte[]? LoadReplayCursorKey(string? path, bool required)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            if (required)
                throw new InvalidOperationException("Replay cursor key is unavailable.");
            return null;
        }
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists)
            {
                if (required || file.LinkTarget is not null)
                    throw new InvalidOperationException("Replay cursor key is unavailable.");
                return null;
            }
            if (file.LinkTarget is not null || file.Length != 43)
                throw new InvalidOperationException("Replay cursor key is invalid.");
            var value = File.ReadAllText(file.FullName, System.Text.Encoding.ASCII);
            if (value.Length != 43 || value.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '-' and not '_'))
                throw new InvalidOperationException("Replay cursor key is invalid.");
            return System.Text.Encoding.ASCII.GetBytes(value);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new InvalidOperationException("Replay cursor key is unavailable.", error);
        }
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
