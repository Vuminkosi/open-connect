using System.Net;
using Microsoft.AspNetCore.HttpOverrides;

namespace OpenConnect.Docs.Cloud;

internal static class CloudForwardedHeaders
{
    internal static void Configure(ForwardedHeadersOptions options, string? trustedProxyAddress, string? publicHost)
    {
        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
        options.ForwardLimit = 2;
        if (string.IsNullOrWhiteSpace(trustedProxyAddress))
            return;
        if (!IPAddress.TryParse(trustedProxyAddress, out var proxy) || proxy.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork ||
            IPAddress.IsLoopback(proxy) || proxy.Equals(IPAddress.Any) || proxy.Equals(IPAddress.Broadcast) || proxy.GetAddressBytes()[0] >= 224)
            throw new InvalidOperationException("The Cloud trusted proxy address must be a valid unicast IPv4 address.");
        if (string.IsNullOrWhiteSpace(publicHost) || Uri.CheckHostName(publicHost) is not (UriHostNameType.Dns or UriHostNameType.IPv4))
            throw new InvalidOperationException("The Cloud public host must be a valid DNS name or IPv4 address.");
        options.ForwardLimit = 1;
        options.KnownProxies.Add(proxy);
        options.AllowedHosts.Add(publicHost);
    }
}
