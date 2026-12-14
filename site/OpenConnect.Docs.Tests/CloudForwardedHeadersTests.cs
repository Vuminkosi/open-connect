using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OpenConnect.Docs.Cloud;
using Xunit;

namespace OpenConnect.Docs.Tests;

public sealed class CloudForwardedHeadersTests
{
    [Theory]
    [InlineData("172.30.41.10", true)]
    [InlineData("172.30.41.11", false)]
    public async Task OnlyTrustedProxyCanSetPublicSchemeAndHost(string remoteAddress, bool trusted)
    {
        var options = new ForwardedHeadersOptions();
        CloudForwardedHeaders.Configure(options, "172.30.41.10", "beta.example.test");
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(remoteAddress);
        context.Request.Scheme = "http";
        context.Request.Host = new HostString("documentation-site");
        context.Request.Headers["X-Forwarded-For"] = "203.0.113.8";
        context.Request.Headers["X-Forwarded-Proto"] = "https";
        context.Request.Headers["X-Forwarded-Host"] = "beta.example.test";
        var middleware = new ForwardedHeadersMiddleware(_ => Task.CompletedTask, NullLoggerFactory.Instance, Options.Create(options));

        await middleware.Invoke(context);

        Assert.Equal(trusted ? "https" : "http", context.Request.Scheme);
        Assert.Equal(trusted ? "beta.example.test" : "documentation-site", context.Request.Host.Value);
    }

    [Theory]
    [InlineData("not-an-ip")]
    [InlineData("127.0.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("224.0.0.1")]
    public void InvalidProxyConfigurationFailsClosed(string address) =>
        Assert.Throws<InvalidOperationException>(() => CloudForwardedHeaders.Configure(new ForwardedHeadersOptions(), address, "beta.example.test"));

    [Fact]
    public void InvalidPublicHostFailsClosed() =>
        Assert.Throws<InvalidOperationException>(() => CloudForwardedHeaders.Configure(new ForwardedHeadersOptions(), "172.30.41.10", "example.test/path"));

    [Fact]
    public async Task TrustedProxyCannotSetAnUnapprovedForwardedHost()
    {
        var options = new ForwardedHeadersOptions();
        CloudForwardedHeaders.Configure(options, "172.30.41.10", "beta.example.test");
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("172.30.41.10");
        context.Request.Host = new HostString("documentation-site");
        context.Request.Headers["X-Forwarded-Host"] = "unapproved.example.test";
        var middleware = new ForwardedHeadersMiddleware(_ => Task.CompletedTask, NullLoggerFactory.Instance, Options.Create(options));

        await middleware.Invoke(context);

        Assert.Equal("documentation-site", context.Request.Host.Value);
    }
}
