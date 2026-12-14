using System.ClientModel;
using System.Net;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Chat;
using OpenConnect.Abstractions.Persistence;
using OpenConnect.Agents.Execution;
using OpenConnect.Agents.Templates;
using OpenConnect.Core;
using OpenConnect.Core.Configuration;
using OpenConnect.Docs.AssistantHost;
using OpenConnect.Docs.AssistantHost.Execution;
using OpenConnect.Docs.AssistantHost.Identity;
using OpenConnect.Docs.AssistantHost.LiveUI;
using OpenConnect.Docs.AssistantHost.Sessions;
using OpenConnect.Docs.AssistantHost.Speech;
using OpenConnect.Docs.AssistantHost.Voice;
using OpenConnect.Docs.Services;
using OpenConnect.Hosting.AspNetCore;
using OpenConnect.Hosting.AspNetCore.Execution;
using OpenConnect.Hosting.AspNetCore.Protection;
using OpenConnect.LiveUI.Hosting;
using OpenConnect.LiveUI.Inference;
using OpenConnect.Persistence.EFCore.Context;

var builder = WebApplication.CreateBuilder(args);
OpenConnect.Docs.Cloud.GeneratedBootstrapConfiguration.Add(
    builder.Configuration, Environment.GetEnvironmentVariable("OPENCONNECT_GENERATED_CONFIG"));
OpenConnect.Bootstrap.PostgresSecretConfiguration.Add(builder.Configuration,
    Environment.GetEnvironmentVariable("OPENCONNECT_POSTGRES_PASSWORD_FILE"), "ConnectionStrings:Default");
OpenConnect.Bootstrap.NatsSecretConfiguration.Add(builder.Configuration,
    Environment.GetEnvironmentVariable("OPENCONNECT_NATS_PASSWORD_FILE"), "Nats:Url",
    builder.Configuration["OPENCONNECT_NATS_USER"] ?? "openconnect_app");
OpenConnect.Bootstrap.MinioSecretConfiguration.Add(builder.Configuration,
    Environment.GetEnvironmentVariable("OPENCONNECT_MINIO_ACCESS_FILE"),
    Environment.GetEnvironmentVariable("OPENCONNECT_MINIO_SECRET_FILE"));
OpenConnect.Bootstrap.MinioSecretConfiguration.AddMessaging(builder.Configuration,
    Environment.GetEnvironmentVariable("OPENCONNECT_MESSAGING_MINIO_ACCESS_FILE"),
    Environment.GetEnvironmentVariable("OPENCONNECT_MESSAGING_MINIO_SECRET_FILE"));
OpenConnect.Bootstrap.WorkerSecretConfiguration.Add(builder.Configuration,
    Environment.GetEnvironmentVariable("OPENCONNECT_WORKER_TOKEN_FILE"),
    Environment.GetEnvironmentVariable("OPENCONNECT_SCAN_TOKEN_FILE"),
    Environment.GetEnvironmentVariable("OPENCONNECT_WORKER_SIGNING_KEY_FILE"));

if (args.Contains("--migrate-only", StringComparer.OrdinalIgnoreCase))
{
    var exitCode = await ProductionHostRegistration.RunMigrationsOnlyAsync(builder);
    Environment.ExitCode = exitCode;
    return;
}

var isDevelopment = builder.Environment.IsDevelopment();

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(_ =>
        RateLimitPartition.GetFixedWindowLimiter("documentation", _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 120,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
            AutoReplenishment = true
        }));
});
builder.Services.AddHttpClient("openconnect-kokoro", client => client.Timeout = TimeSpan.FromSeconds(60));
VoiceReadinessRegistration.AddVoiceReadiness(builder.Services, builder.Configuration);
builder.Services.Configure<OpenConnectVoiceOptions>(options =>
{
    var enabled = builder.Configuration.GetValue<bool>("OpenConnect:Assistant:EnableContinuousVoice");
    options.EnableContinuousConversation = enabled;
    options.EnableStreamingSpeechOutput = enabled;
});
builder.Services.AddOpenConnectSpeechToText(builder.Configuration);

if (isDevelopment)
{
    var tenant = builder.Configuration["OpenConnect:Assistant:VisitorTenant"];
    var key = builder.Configuration["OpenConnect:Assistant:VisitorSigningKey"];
    var endpoint = builder.Configuration["OpenConnect:Assistant:Model:Endpoint"];
    var model = builder.Configuration["OpenConnect:Assistant:Model:Name"];
    var apiKey = builder.Configuration["OpenConnect:Assistant:Model:ApiKey"];
    if (string.IsNullOrWhiteSpace(tenant) || string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(model) ||
        string.IsNullOrWhiteSpace(apiKey) || !Uri.TryCreate(endpoint, UriKind.Absolute, out var modelEndpoint) ||
        modelEndpoint.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(modelEndpoint.UserInfo) ||
        !string.IsNullOrEmpty(modelEndpoint.Query) || !string.IsNullOrEmpty(modelEndpoint.Fragment))
        throw new InvalidOperationException("The documentation assistant host requires visitor identity and HTTPS model settings.");

    builder.Services.AddSingleton(new DocumentationGatewayVisitorTokens(tenant, key));
    builder.Services.AddAuthentication(VisitorAuthenticationHandler.SchemeName)
        .AddScheme<AuthenticationSchemeOptions, VisitorAuthenticationHandler>(VisitorAuthenticationHandler.SchemeName, _ => { });
    builder.Services.AddAuthorization();
    builder.Services.AddOpenConnect(options => options.Privacy.Enabled = true);
    builder.Services.AddOpenConnectAgent("documentation-assistant");
    builder.Services.AddOpenConnectTaskExecution(options => { options.Capacity = 32; options.MaxRetainedTasks = 2048; });
    builder.Services.AddSingleton<IHostTaskExecutionAuthorizer, DocumentationTaskAuthorizer>();
    builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
    builder.Services.AddOpenConnectNativeAgentSessionProtection();
    builder.Services.AddSingleton<INativeAgentSessionStore, LocalNativeSessionStore>();
    builder.Services.AddSingleton<INativeSessionTurnGate, LocalNativeTurnGate>();
    builder.Services.AddSingleton<ILiveUIHostExecutionInputsFactory, DocumentationExecutionInputsFactory>();
    builder.Services.AddSingleton<IDocumentationTaskChatProvider, DevelopmentTaskChatProvider>();
    builder.Services.AddSingleton<IChatClient>(_ => new ChatClient(model, new ApiKeyCredential(apiKey),
        new OpenAIClientOptions { Endpoint = modelEndpoint }).AsIChatClient());
    builder.Services.AddOpenConnectLiveUIHostExecution();
}
else
{
    ProductionHostRegistration.ConfigureProductionServices(builder);
}

var workerEndpoint = builder.Configuration["OpenConnect:LiveUI:Inference:Worker:Endpoint"];
var workerToken = builder.Configuration["OpenConnect:LiveUI:Inference:Worker:Token"];
if (!string.IsNullOrWhiteSpace(workerEndpoint) || !string.IsNullOrWhiteSpace(workerToken))
{
    if (!Uri.TryCreate(workerEndpoint, UriKind.Absolute, out var workerUri) || string.IsNullOrWhiteSpace(workerToken) ||
        workerToken.Any(char.IsWhiteSpace) || workerToken.Any(char.IsControl))
        throw new InvalidOperationException("LiveUI worker configuration requires a private endpoint and token.");
    builder.Services.AddLiveUILocalWorkerInferenceProvider(options =>
    {
        options.Endpoint = workerUri;
        options.BearerToken = workerToken;
    }, registerRouterProvider: false);
}
builder.Services.AddScoped<IDocumentationWorkerPlanner, DocumentationWorkerPlanner>();
builder.Services.AddScoped<DocumentationLiveUIPlanner>();

var app = builder.Build();
if (isDevelopment)
{
    app.Use(async (context, next) =>
    {
        var address = context.Connection.RemoteIpAddress;
        if (!context.Request.IsHttps || address is null || !IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        await next(context);
    });
}
else
{
    app.UseForwardedHeaders();
}

app.UseAuthentication();
app.UseRateLimiter();
app.UseAuthorization();
app.UseMiddleware<SpeechPrivacyMiddleware>();
app.UseWebSockets();

app.MapGet("/health/live", () => Results.Ok(new { status = "live", service = "application-gateway" }));
app.MapGet("/health/ready", async (IServiceProvider services, CancellationToken cancellationToken) =>
{
    if (isDevelopment)
        return Results.Ok(new { status = "ready", mode = "development" });
    var failure = await ProductionReadiness.GetFailureReasonAsync(services, cancellationToken);
    if (failure is null)
        return Results.Ok(new { status = "ready", mode = "production" });
    app.Logger.LogWarning("Application gateway readiness unavailable: {Reason}", failure);
    return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
});

app.MapGet("/internal/docs/voice/model-ready", async (HttpContext context, DocumentationVoiceReadiness readiness, CancellationToken cancellationToken) =>
{
    context.Response.Headers.CacheControl = "no-store";
    return Results.Ok(new { available = await readiness.IsAvailableAsync(cancellationToken) });
}).RequireAuthorization();
app.MapOpenConnect();
app.MapDocumentationLiveUIInference();
app.Run();

public partial class Program;
