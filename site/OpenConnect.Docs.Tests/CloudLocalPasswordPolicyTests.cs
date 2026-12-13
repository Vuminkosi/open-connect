using OpenConnect.Docs.Cloud;
using Xunit;

namespace OpenConnect.Docs.Tests;

public sealed class CloudLocalPasswordPolicyTests
{
    private const string ValidPassphrase = "Correct-Horse-Battery-Staple-9!";

    [Fact]
    public void MinimumLengthIsTwelve()
    {
        Assert.Equal(12, CloudLocalPasswordPolicy.MinimumLength);
        Assert.Equal(CloudLocalPasswordPolicyResult.TooShort,
            CloudLocalPasswordPolicy.Evaluate("Zx9w8v7u6t5", null, null)); // 11 characters
        Assert.Equal(CloudLocalPasswordPolicyResult.Valid,
            CloudLocalPasswordPolicy.Evaluate("Zx9w8v7u6t5s", null, null)); // 12 characters
    }

    [Fact]
    public void MissingPasswordIsRejected() =>
        Assert.Equal(CloudLocalPasswordPolicyResult.Missing,
            CloudLocalPasswordPolicy.Evaluate(null, null, null));

    [Theory]
    [InlineData("PASSWORD1234")]
    [InlineData("Password1234")]
    [InlineData("qwerty123456")]
    [InlineData("aaaaaaaaaaaa")]
    public void DenyListIsCaseInsensitive(string password) =>
        Assert.Equal(CloudLocalPasswordPolicyResult.IsCommon,
            CloudLocalPasswordPolicy.Evaluate(password, "admin@example.com", "Example Org"));

    [Fact]
    public void PasswordEqualToTheEmailIsRejected() =>
        Assert.Equal(CloudLocalPasswordPolicyResult.MatchesIdentity,
            CloudLocalPasswordPolicy.Evaluate("admin@example.com", "Admin@Example.com", "Example Org"));

    [Fact]
    public void PasswordEqualToTheEmailLocalPartIsRejected() =>
        Assert.Equal(CloudLocalPasswordPolicyResult.MatchesIdentity,
            CloudLocalPasswordPolicy.Evaluate("aliceverylong", "AliceVeryLong@example.com", "Example Org"));

    [Fact]
    public void PasswordEqualToTheOrganizationNameIsRejected() =>
        Assert.Equal(CloudLocalPasswordPolicyResult.MatchesIdentity,
            CloudLocalPasswordPolicy.Evaluate("Example Organization", "admin@example.com", "Example Organization"));

    [Fact]
    public void ValidPassphraseIsAccepted() =>
        Assert.Equal(CloudLocalPasswordPolicyResult.Valid,
            CloudLocalPasswordPolicy.Evaluate(ValidPassphrase, "admin@example.com", "Example Org"));

    [Fact]
    public void ResultCodesAreStableAndOnlyValidHasNoCode()
    {
        Assert.Null(CloudLocalPasswordPolicy.Code(CloudLocalPasswordPolicyResult.Valid));
        Assert.Equal(CloudLocalIdentityCodes.PasswordTooShort,
            CloudLocalPasswordPolicy.Code(CloudLocalPasswordPolicyResult.TooShort));
        Assert.Equal(CloudLocalIdentityCodes.PasswordIsCommon,
            CloudLocalPasswordPolicy.Code(CloudLocalPasswordPolicyResult.IsCommon));
        Assert.Equal(CloudLocalIdentityCodes.PasswordMatchesIdentity,
            CloudLocalPasswordPolicy.Code(CloudLocalPasswordPolicyResult.MatchesIdentity));
        Assert.Equal(CloudLocalIdentityCodes.PasswordMissing,
            CloudLocalPasswordPolicy.Code(CloudLocalPasswordPolicyResult.Missing));
    }
}
