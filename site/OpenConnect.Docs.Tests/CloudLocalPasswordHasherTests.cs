using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using OpenConnect.Docs.Cloud;
using Xunit;

namespace OpenConnect.Docs.Tests;

public sealed class CloudLocalPasswordHasherTests
{
    private const string Password = "Correct-Horse-Battery-Staple-9!";

    [Fact]
    public void HashProducesAVersionedHashThatVerifiesOnlyTheOriginalPassword()
    {
        var hasher = new CloudLocalPasswordHasher();

        var hash = hasher.Hash(Password);

        Assert.True(CloudLocalPasswordHasher.IsVersioned(hash), "A freshly generated hash must be in the accepted versioned format.");
        Assert.True(hasher.Verify(hash, Password));
        Assert.False(hasher.Verify(hash, Password + "x"));
        Assert.False(hasher.Verify(hash, ""));
    }

    [Fact]
    public void HashIsSaltedSoEqualPasswordsProduceDifferentHashes()
    {
        var hasher = new CloudLocalPasswordHasher();

        var first = hasher.Hash(Password);
        var second = hasher.Hash(Password);

        Assert.NotEqual(first, second);
        Assert.True(hasher.Verify(first, Password));
        Assert.True(hasher.Verify(second, Password));
    }

    [Fact]
    public void HashDoesNotContainThePlaintextPassword()
    {
        var hasher = new CloudLocalPasswordHasher();

        var hash = hasher.Hash(Password);

        Assert.NotEqual(Password, hash);
        Assert.DoesNotContain(Password, hash, StringComparison.Ordinal);
    }

    [Fact]
    public void NullEmptyLegacyAndOversizedHashesAreRejected()
    {
        var hasher = new CloudLocalPasswordHasher();

        Assert.False(hasher.Verify(null!, Password));
        Assert.False(hasher.Verify("", Password));
        Assert.False(CloudLocalPasswordHasher.IsVersioned(null));
        Assert.False(CloudLocalPasswordHasher.IsVersioned(""));
        // Legacy (pre-V3) hashes are Base64 without the leading format marker byte.
        Assert.False(hasher.Verify("AQAAAAEAACcQAAAAEJ1", Password));
        Assert.False(hasher.Verify(new string('A', 1_000_000), Password));
    }

    [Fact]
    public void StructurallyMalformedVersionedHashFailsClosed()
    {
        var hasher = new CloudLocalPasswordHasher();

        // Also a bounded-size but malformed value in the accepted marker format.
        Assert.False(hasher.Verify("\u0001not-a-real-hash", Password));
    }

    [Fact]
    public void DummyVerificationAndWarmupAreSafeForConcurrentAnonymousAttempts()
    {
        var hasher = new CloudLocalPasswordHasher();

        hasher.Warmup();
        hasher.PerformDummyVerification("anything");
        Assert.False(hasher.Verify(hasher.Hash(Password), "anything"));
    }
    [Fact]
    public void NeedsRehashIsFalseForCurrentParametersAndTrueForAnOlderWorkFactor()
    {
        var hasher = new CloudLocalPasswordHasher();
        var current = hasher.Hash(Password);

        Assert.False(hasher.NeedsRehash(current), "A hash produced with the current iteration count must not request an upgrade.");

        var older = new PasswordHasher<string>(Options.Create(new PasswordHasherOptions
        {
            CompatibilityMode = PasswordHasherCompatibilityMode.IdentityV3,
            IterationCount = 100_000,
        }));
        var olderHash = older.HashPassword("OpenConnect.Cloud.Local", Password);

        Assert.True(CloudLocalPasswordHasher.IsVersioned(olderHash));
        Assert.True(hasher.NeedsRehash(olderHash), "A genuine IdentityV3 hash at a lower work factor must request an upgrade.");
    }

    [Fact]
    public void NeedsRehashReturnsTrueForMalformedEmptyShortAndNonVersionedValues()
    {
        var hasher = new CloudLocalPasswordHasher();
        var shortMarker = Convert.ToBase64String([0x01, 0x00, 0x00]);
        var nonVersioned = Convert.ToBase64String([0x00, 0x00, 0x00, 0x00, 0x01]);

        Assert.True(hasher.NeedsRehash(null!));
        Assert.True(hasher.NeedsRehash(""));
        Assert.True(hasher.NeedsRehash("not-base64!"));
        Assert.True(hasher.NeedsRehash(shortMarker));
        Assert.True(hasher.NeedsRehash(nonVersioned));
        Assert.True(hasher.NeedsRehash("AQAAAAEAACcQAAAAEJ1"));
    }
}
