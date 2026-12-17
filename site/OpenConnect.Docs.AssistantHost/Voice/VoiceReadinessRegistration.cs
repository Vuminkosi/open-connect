using OpenConnect.Docs.Cloud;

namespace OpenConnect.Docs.AssistantHost.Voice;

internal static class VoiceReadinessRegistration
{
    internal static void AddVoiceReadiness(IServiceCollection services, IConfiguration configuration)
    {
        var client = services.AddHttpClient<DocumentationVoiceReadiness>();
        var kokoroClient = services.AddHttpClient("openconnect-kokoro", http => http.Timeout = TimeSpan.FromSeconds(60));
        if (configuration.GetValue<bool>("Workers:MutualTls:Enabled"))
        {
            services.AddSingleton(_ => new SecurityWorkerMtlsTransport(configuration, "Workers:MutualTls"));
            client.ConfigurePrimaryHttpMessageHandler(sp => sp.GetRequiredService<SecurityWorkerMtlsTransport>().CreateHandler())
                .SetHandlerLifetime(Timeout.InfiniteTimeSpan);
            kokoroClient.ConfigurePrimaryHttpMessageHandler(sp => sp.GetRequiredService<SecurityWorkerMtlsTransport>().CreateHandler())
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
            kokoroClient.ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                UseProxy = false,
            });
        }
    }
}
