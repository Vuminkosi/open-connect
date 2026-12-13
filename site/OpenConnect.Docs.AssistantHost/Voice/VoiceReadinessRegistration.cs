using OpenConnect.Docs.Cloud;

namespace OpenConnect.Docs.AssistantHost.Voice;

internal static class VoiceReadinessRegistration
{
    internal static void AddVoiceReadiness(IServiceCollection services, IConfiguration configuration)
    {
        var client = services.AddHttpClient<DocumentationVoiceReadiness>();
        if (configuration.GetValue<bool>("Workers:MutualTls:Enabled"))
        {
            services.AddSingleton(_ => new SecurityWorkerMtlsTransport(configuration, "Workers:MutualTls"));
            client.ConfigurePrimaryHttpMessageHandler(sp => sp.GetRequiredService<SecurityWorkerMtlsTransport>().Handler)
                .SetHandlerLifetime(Timeout.InfiniteTimeSpan);
        }
        else
        {
            client.ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                UseProxy = false,
            });
        }
    }
}
