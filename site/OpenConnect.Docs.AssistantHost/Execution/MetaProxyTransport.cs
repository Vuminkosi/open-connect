using System.Net;
using System.Text.RegularExpressions;

namespace OpenConnect.Docs.AssistantHost.Execution;

/// <summary>Creates an authenticated CONNECT transport for the approved Meta origin.</summary>
internal sealed class MetaProxyTransport : IDisposable
{
    internal HttpClient Client { get; }

    internal MetaProxyTransport(IConfiguration configuration, Uri endpoint, bool required = false)
    {
        var proxyValue = configuration["OPENCONNECT_META_PROXY_URL"];
        if (string.IsNullOrEmpty(proxyValue))
        {
            if (required)
                throw new InvalidOperationException("meta_proxy_configuration_missing");
            Client = new HttpClient();
            return;
        }
        if (endpoint.Scheme != Uri.UriSchemeHttps || !string.Equals(endpoint.Host, "api.meta.ai", StringComparison.OrdinalIgnoreCase) ||
            endpoint.Port != 443 || !Uri.TryCreate(proxyValue, UriKind.Absolute, out var proxy) ||
            proxy.Scheme != Uri.UriSchemeHttp || !string.Equals(proxy.Host, "meta-egress", StringComparison.OrdinalIgnoreCase) ||
            proxy.Port != 8080 || proxy.AbsolutePath != "/" || !string.IsNullOrEmpty(proxy.UserInfo) ||
            !string.IsNullOrEmpty(proxy.Query) || !string.IsNullOrEmpty(proxy.Fragment))
            throw new InvalidOperationException("meta_proxy_configuration_invalid");
        var path = configuration["OPENCONNECT_META_PROXY_TOKEN_FILE"];
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new InvalidOperationException("meta_proxy_token_path_invalid");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var bytes = new byte[129];
        var count = 0;
        while (count < bytes.Length)
        {
            var read = stream.Read(bytes, count, bytes.Length - count);
            if (read == 0)
                break;
            count += read;
        }
        if (count is < 32 or > 128)
            throw new InvalidOperationException("meta_proxy_token_invalid");
        var token = System.Text.Encoding.ASCII.GetString(bytes, 0, count);
        Array.Clear(bytes);
        if (!Regex.IsMatch(token, "^[A-Za-z0-9_-]{32,128}$", RegexOptions.CultureInvariant))
            throw new InvalidOperationException("meta_proxy_token_invalid");
        Client = new HttpClient(CreateHandler(proxy, token)) { Timeout = TimeSpan.FromMinutes(3) };
    }

    internal static SocketsHttpHandler CreateHandler(Uri proxy, string token) => new()
    {
        Proxy = new WebProxy(proxy) { Credentials = new NetworkCredential("openconnect", token) },
        UseProxy = true,
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(10),
    };

    public void Dispose() => Client.Dispose();
}
