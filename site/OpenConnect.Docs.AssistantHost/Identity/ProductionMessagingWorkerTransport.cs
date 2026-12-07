using OpenConnect.Docs.Cloud;
using OpenConnect.IMessaging;

namespace OpenConnect.Docs.AssistantHost.Identity;

internal static class ProductionMessagingWorkerTransport
{
    internal static MessagingWorkerClient Create(IConfiguration configuration, SecurityWorkerMtlsTransport transport, TimeProvider clock)
    {
        var options = ResolveOptions(configuration);
        var client = new HttpClient(transport.Handler, disposeHandler: false) { Timeout = options.RequestTimeout };
        try
        {
            return new MessagingWorkerClient(client, new Uri(options.WorkerEndpoint!), options, clock, ownsClient: true);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    internal static MessagingWorkerOptions ResolveOptions(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var endpoint = configuration["Workers:IMessaging:Endpoint"];
        var token = configuration["OPENCONNECT_WORKER_TOKEN"];
        var signing = configuration["OPENCONNECT_WORKER_SIGNING_KEY"];
        if (configuration.GetValue<bool>("Workers:MutualTls:Enabled") != true ||
            !Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.AbsolutePath != "/" || !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) ||
            string.IsNullOrWhiteSpace(token) || token.Any(char.IsWhiteSpace) || token.Any(char.IsControl) ||
            signing is not { Length: >= 64 and <= 256 } || signing.Length % 2 != 0 ||
            signing.Any(character => !char.IsAsciiHexDigitLower(character)))
            throw new InvalidOperationException("Messaging worker transport configuration is invalid.");
        var options = new MessagingWorkerOptions
        {
            Enabled = true,
            InAppEnabled = true,
            WorkerEndpoint = uri.AbsoluteUri,
            BearerToken = token,
            SigningKey = Convert.FromHexString(signing)
        };
        options.Validate();
        return options;
    }
}
