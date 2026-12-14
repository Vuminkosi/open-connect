using NATS.Client.Core;
using Xunit;

namespace OpenConnect.Transport.Tests;

public sealed class NatsCredentialUrlTests
{
    [Fact]
    public async Task EscapedPasswordIsDecodedByTheActualNatsClient()
    {
        await using var connection = new NatsConnection(NatsOpts.Default with
        {
            Url = "nats://application:safe%40token%3A123@nats:4222/"
        });
        Assert.Equal("application", connection.Opts.AuthOpts.Username);
        Assert.Equal("safe@token:123", connection.Opts.AuthOpts.Password);
    }
}
