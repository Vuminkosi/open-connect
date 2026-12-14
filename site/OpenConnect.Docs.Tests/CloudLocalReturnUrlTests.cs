using OpenConnect.Docs.Cloud;
using Xunit;

namespace OpenConnect.Docs.Tests;

public sealed class CloudLocalReturnUrlTests
{
    [Theory]
    [InlineData("/cloud", "/cloud")]
    [InlineData("/cloud/", "/cloud/")]
    [InlineData("/cloud/tenants", "/cloud/tenants")]
    [InlineData("/cloud/tenants/1/applications?tab=keys#top", "/cloud/tenants/1/applications?tab=keys#top")]
    [InlineData("/cloud?error=authentication_failed", "/cloud?error=authentication_failed")]
    public void AcceptsSameSiteCloudPaths(string supplied, string expected) =>
        Assert.Equal(expected, CloudLocalReturnUrl.Resolve(supplied));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("//evil.example")]
    [InlineData("/cloud\\evil.example")]
    [InlineData("https://evil.example/cloud")]
    [InlineData("http://evil.example")]
    [InlineData("cloud")]
    [InlineData("/cloudy")]
    [InlineData("/cloud/sign-in")]
    [InlineData("/cloud/sign-in?returnUrl=%2Fcloud")]
    [InlineData("/cloud/signin-oidc")]
    public void RejectsUnsafeOrLoopingDestinations(string? supplied) =>
        Assert.Equal(CloudLocalReturnUrl.Default, CloudLocalReturnUrl.Resolve(supplied));

    [Fact]
    public void RejectsControlCharactersAndOversizedValues()
    {
        Assert.Equal(CloudLocalReturnUrl.Default, CloudLocalReturnUrl.Resolve("/cloud/\nnext"));
        Assert.Equal(CloudLocalReturnUrl.Default, CloudLocalReturnUrl.Resolve("/cloud/" + new string('a', 2048)));
    }
}
