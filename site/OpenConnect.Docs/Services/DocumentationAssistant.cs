using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using MudBlazor.Services;
using OpenConnect.Client;
using OpenConnect.Components.Blazor;
using OpenConnect.Components.Blazor.Voice;
using OpenConnect.Components.Contracts;
using OpenConnect.Docs.Cloud;
using OpenConnect.Docs.Components.AssistantShowcase;
using OpenConnect.Docs.Services.AnalyticsDemo;
using OpenConnect.Docs.Services.DocumentDemo;
using OpenConnect.Docs.Services.KnowledgeDemo;
using OpenConnect.Docs.Services.Voice;
using OpenConnect.LiveUI;
using OpenConnect.LiveUI.Blazor;
using OpenConnect.LiveUI.Inference;

namespace OpenConnect.Docs.Services;

public sealed record DocumentationAssistantAvailability(bool Configured)
{
    public string Status => Configured ? "configured" : "unavailable";
}

public static class DocumentationAssistant
{
    public static IServiceCollection AddDocumentationAssistant(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        // AllowInsecureHttp is an explicit opt-in for a plain-HTTP gateway reachable only over a private
        // docker-network host. It must never be enabled for a public endpoint; in that case TLS is
        // provided by the surrounding network and this flag stays false (the default).
        var allowInsecureHttp = configuration.GetValue<bool>("OpenConnect:Assistant:AllowInsecureHttp");
        var gateway = ResolveGateway(configuration, environment, allowInsecureHttp);
        var configured = gateway is not null;
        services.AddSingleton(new DocumentationAssistantAvailability(configured));
        services.AddSingleton(provider => DocumentationLiveUIManifest.Create(
            provider.GetRequiredService<DocumentationContentStore>().Documents,
            provider.GetRequiredService<GeneratedApiStore>().Documents.Count > 0,
            configuration.GetValue<bool>("OpenConnect:DocumentDemo:Enabled"),
            configuration.GetValue<bool>("OpenConnect:KnowledgeDemo:Enabled")));
        services.AddMudServices();
        services.AddOpenConnectComponent<DocumentationGuidesCard>(new OpenConnectComponentDescriptor(
            "documentation-guides", "Integration guides", "Links to getting started, privacy and LiveUI documentation."));
        if (configured)
        {
            var credential = configuration["OpenConnect:Assistant:GatewayBearer"];
            var hostAccessEnabled = configuration.GetValue<bool>("OpenConnect:Assistant:HostAccess:Enabled");
            var visitorKey = configuration["OpenConnect:Assistant:VisitorSigningKey"];
            var visitorTenant = configuration["OpenConnect:Assistant:VisitorTenant"];
            var visitorIdentityEnabled = !string.IsNullOrWhiteSpace(visitorKey) || !string.IsNullOrWhiteSpace(visitorTenant);
            var localVoiceReadiness = configuration.GetValue<bool>("OpenConnect:Assistant:LocalVoiceReadinessEnabled");
            if (visitorIdentityEnabled && (!string.IsNullOrEmpty(credential) ||
                string.IsNullOrWhiteSpace(visitorKey) || string.IsNullOrWhiteSpace(visitorTenant) ||
                (gateway!.Scheme != Uri.UriSchemeHttps && !allowInsecureHttp)))
                throw new InvalidOperationException("The documentation visitor identity requires HTTPS, a tenant and signing key, without a shared gateway bearer.");
            if (localVoiceReadiness && (!visitorIdentityEnabled || !gateway!.IsLoopback))
                throw new InvalidOperationException("Local voice readiness requires visitor identity and a loopback application host.");
            if (!string.IsNullOrEmpty(credential) &&
                (credential.Any(char.IsWhiteSpace) || credential.Any(char.IsControl) ||
                 (gateway!.Scheme != Uri.UriSchemeHttps && !allowInsecureHttp && !(environment.IsDevelopment() && gateway.IsLoopback))))
                throw new InvalidOperationException("The assistant gateway credential requires HTTPS or a development loopback gateway and a valid bearer token.");
            services.AddOpenConnectClient(options =>
            {
                options.ApiBaseAddress = gateway;
                options.AllowInsecureHttp = environment.IsDevelopment() || allowInsecureHttp;
            });
            services.AddTransient<DocumentationGatewayDiagnosticsHandler>();
            services.AddHttpClient(nameof(IOpenConnectClient))
                .AddHttpMessageHandler<DocumentationGatewayDiagnosticsHandler>();
            if (!string.IsNullOrEmpty(credential))
                services.AddHttpClient(nameof(IOpenConnectClient), client =>
                    client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", credential));
            if (visitorIdentityEnabled)
            {
                services.AddSingleton(new DocumentationGatewayVisitorTokens(visitorTenant!, visitorKey!));
                services.AddOpenConnectVoiceBridge(options =>
                {
                    options.GatewayBaseAddress = gateway!;
                    options.AllowLoopbackHttp = environment.IsDevelopment() || allowInsecureHttp;
                    // AllowInsecureHttp is a private docker-network gateway opt-in only; TLS is provided by the
                    // surrounding network. Never enable this for a public endpoint.
                    options.AllowInsecureHttp = allowInsecureHttp;
                });
                services.AddScoped<DocumentationGatewayVisitorIdentity>();
                if (localVoiceReadiness)
                    services.AddScoped(provider => new DocumentationVoiceAvailability(CreateVisitorClient(provider)));
                services.AddScoped<IOpenConnectClient>(provider => new OpenConnectClient(
                    CreateVisitorClient(provider), Options.Create(provider.GetRequiredService<OpenConnectClientOptions>())));
                services.AddScoped(provider =>
                {
                    var client = CreateVisitorClient(provider);
                    client.Timeout = Timeout.InfiniteTimeSpan;
                    return new GatewayWorkerLiveUIInferenceProvider(client);
                });
                services.AddScoped<ILiveUIInferenceProvider>(provider => provider.GetRequiredService<GatewayWorkerLiveUIInferenceProvider>());
            }
            else if (!environment.IsDevelopment() && string.IsNullOrEmpty(credential))
            {
                services.AddOpenConnectVoiceBridge(options =>
                {
                    options.GatewayBaseAddress = gateway!;
                    options.AllowLoopbackHttp = false;
                    options.ApplyForwardedHeaders = true;
                    // AllowInsecureHttp is a private docker-network gateway opt-in only; TLS is provided by the
                    // surrounding network. Never enable this for a public endpoint.
                    options.AllowInsecureHttp = allowInsecureHttp;
                });
                services.AddHttpClient(nameof(IOpenConnectClient)).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
                {
                    AllowAutoRedirect = false,
                    UseCookies = false
                });
                if (hostAccessEnabled)
                {
                    services.AddScoped<DocumentationAssistantHostAccessSession>(provider => new DocumentationAssistantHostAccessSession(
                        provider.GetRequiredService<AuthenticationStateProvider>(),
                        configuration["OpenConnect:Cloud:Identity:Authority"], provider.GetRequiredService<TimeProvider>(),
                        cancellation => provider.GetRequiredService<CloudApplicationGrantIssuer>().IssueAsync(
                            HostAccessIdentities.HostSubject,
                            HostAccessIdentities.PlatformTenantId,
                            HostAccessIdentities.AssistantApplicationId,
                            cancellation)));
                    services.AddScoped<IDocumentationAssistantTokenSource>(provider => provider.GetRequiredService<DocumentationAssistantHostAccessSession>());
                    services.AddScoped(provider => new DocumentationAssistantGatewayTransport(
                        provider.GetRequiredService<IHttpMessageHandlerFactory>(), provider.GetRequiredService<IDocumentationAssistantTokenSource>(), gateway!, allowInsecureHttp));
                    services.AddScoped<IOpenConnectClient>(provider => CreateTokenAuthenticatedClient(provider, gateway!));
                    services.AddScoped(provider => new GatewayWorkerLiveUIInferenceProvider(
                        provider.GetRequiredService<DocumentationAssistantGatewayTransport>().Client));
                    services.AddScoped<ILiveUIInferenceProvider>(provider => provider.GetRequiredService<GatewayWorkerLiveUIInferenceProvider>());
                }
                else
                {
                    services.AddScoped<DocumentationAssistantGrantSession>(provider => new DocumentationAssistantGrantSession(
                        provider.GetRequiredService<AuthenticationStateProvider>(),
                        configuration["OpenConnect:Cloud:Identity:Authority"], provider.GetRequiredService<TimeProvider>(),
                        (subject, tenant, application, cancellation) =>
                            provider.GetRequiredService<CloudApplicationGrantIssuer>().IssueAsync(subject, tenant, application, cancellation)));
                    services.AddScoped<IDocumentationAssistantTokenSource>(provider => provider.GetRequiredService<DocumentationAssistantGrantSession>());
                    services.AddScoped(provider => new DocumentationAssistantGatewayTransport(
                        provider.GetRequiredService<IHttpMessageHandlerFactory>(), provider.GetRequiredService<IDocumentationAssistantTokenSource>(), gateway!, allowInsecureHttp));
                    services.AddScoped<IOpenConnectClient>(provider => CreateTokenAuthenticatedClient(provider, gateway!));
                    services.AddScoped(provider => new GatewayWorkerLiveUIInferenceProvider(
                        provider.GetRequiredService<DocumentationAssistantGatewayTransport>().Client));
                    services.AddScoped<ILiveUIInferenceProvider>(provider => provider.GetRequiredService<GatewayWorkerLiveUIInferenceProvider>());
                }
            }
        }
        else
        {
            // Keep the actual composer visible without sending data to an unconfigured endpoint.
            services.AddHttpClient<IOpenConnectClient, OpenConnectClient>(client => client.BaseAddress = new Uri("https://127.0.0.1/"))
                .ConfigurePrimaryHttpMessageHandler(() => new UnavailableAssistantHandler());
        }
        services.AddOpenConnectComposer(options =>
        {
            options.Position = ComposerPosition.BottomRight;
            options.EnableTaskProgress = true;
            options.EnableComponentDiscovery = true;
            options.EnableVoiceInput = true;
            options.EnableVoiceOutput = true;
        });
        services.TryAddScoped<ILiveUIActionAuthorizer, DocumentationLiveUIActionAuthorizer>();
        services.Configure<LiveUIInferenceOptions>(options =>
            options.Worker.Enabled = configured && configuration.GetValue<bool>("OpenConnect:Assistant:LiveUIWorkerEnabled"));
        services.AddOpenConnectLiveUIBlazor(options =>
        {
            options.Discovery.EnableRuntimeFallback = true;
            options.Interaction.EnableNavigation = true;
            options.Interaction.EnableHighlighting = true;
            options.Narration.Enabled = true;
            options.Narration.SynchronizeWithSpeech = true;
        });
        services.AddDocumentationDocumentDemo(configuration, environment);
        services.AddDocumentationKnowledgeDemo(configuration, environment);
        services.AddDocumentationAnalyticsDemo(configuration, environment);
        return services;
    }

    private static OpenConnectClient CreateTokenAuthenticatedClient(IServiceProvider provider, Uri gateway)
    {
        var baseOptions = provider.GetRequiredService<OpenConnectClientOptions>();
        var tokenSource = provider.GetRequiredService<IDocumentationAssistantTokenSource>();
        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(IOpenConnectClient));
        client.BaseAddress = gateway;
        var options = new OpenConnectClientOptions
        {
            ApiBaseAddress = baseOptions.ApiBaseAddress,
            WebSocketAddress = baseOptions.WebSocketAddress,
            AllowInsecureHttp = baseOptions.AllowInsecureHttp,
            AllowCrossOriginWebSocketCredentials = baseOptions.AllowCrossOriginWebSocketCredentials,
            Authentication = ClientAuthenticationMode.BearerToken,
            AccessTokenProvider = cancellationToken => new ValueTask<string>(tokenSource.GetTokenAsync(cancellationToken)),
        };
        options.Reconnect.Enabled = baseOptions.Reconnect.Enabled;
        options.Reconnect.ResumeFromLastCursor = baseOptions.Reconnect.ResumeFromLastCursor;
        options.Reconnect.InitialDelay = baseOptions.Reconnect.InitialDelay;
        options.Reconnect.MaxDelay = baseOptions.Reconnect.MaxDelay;
        return new OpenConnectClient(client, Options.Create(options));
    }

    private static HttpClient CreateVisitorClient(IServiceProvider provider)
    {
        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(IOpenConnectClient));
        client.BaseAddress = provider.GetRequiredService<OpenConnectClientOptions>().ApiBaseAddress;
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer",
            provider.GetRequiredService<DocumentationGatewayVisitorIdentity>().Token);
        return client;
    }

    private static Uri? ResolveGateway(IConfiguration configuration, IHostEnvironment environment, bool allowInsecureHttp)
    {
        if (!configuration.GetValue<bool>("OpenConnect:Assistant:Enabled"))
            return null;
        if (!Uri.TryCreate(configuration["OpenConnect:Assistant:GatewayUrl"], UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && !((environment.IsDevelopment() || allowInsecureHttp) && uri.Scheme == Uri.UriSchemeHttp)) ||
            !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new InvalidOperationException("The documentation assistant requires a valid application gateway URL.");
        var path = uri.AbsolutePath.TrimEnd('/');
        if (path.Length == 0)
            return new Uri(uri, "/openconnect/v1/");
        if (!path.EndsWith("/openconnect/v1", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The documentation assistant requires an OpenConnect application gateway endpoint.");
        return new Uri(uri.AbsoluteUri.TrimEnd('/') + "/", UriKind.Absolute);
    }

    private sealed class UnavailableAssistantHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable));
        }
    }
}

internal sealed class DocumentationGatewayVisitorIdentity(DocumentationGatewayVisitorTokens tokens)
{
    public string Token { get; } = tokens.Issue();
}
