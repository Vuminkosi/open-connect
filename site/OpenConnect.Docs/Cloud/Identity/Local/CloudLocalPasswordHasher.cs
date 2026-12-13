using System.Buffers.Binary;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace OpenConnect.Docs.Cloud;

/// <summary>Hash/verify abstraction so authentication and bootstrap logic can be unit-tested without a database.</summary>
public interface ICloudLocalPasswordHasher
{
    string Hash(string password);

    /// <summary>Verifies only versioned hashes; malformed or legacy formats fail closed.</summary>
    bool Verify(string passwordHash, string password);

    /// <summary>
    /// Performs a full verification against an unguessable in-memory hash. Used for unknown
    /// accounts so a failed sign-in costs the same regardless of whether the account exists.
    /// </summary>
    void PerformDummyVerification(string password);

    /// <summary>Ensures the dummy hash exists so the first anonymous attempt is not slower.</summary>
    void Warmup();

    /// <summary>
    /// True when a stored hash should be replaced with one produced under the current
    /// parameters. The default keeps alternative implementations and test doubles no-op.
    /// </summary>
    bool NeedsRehash(string passwordHash) => false;
}

/// <summary>
/// PBKDF2-HMAC-SHA512 password hashing via <see cref="PasswordHasher{TUser}"/> using the
/// versioned IdentityV3 format. Comparison is fixed-time inside the framework hasher.
/// </summary>
public sealed class CloudLocalPasswordHasher : ICloudLocalPasswordHasher
{
    /// <summary>
    /// Explicit OWASP PBKDF2-HMAC-SHA512 work factor. Verification measured ~89 ms on an idle
    /// development host (~178 ms projected at 0.5 CPU, within the ~150-250 ms low-volume sign-in
    /// budget) and ~450-485 ms under current shared-host contention; sign-in is low-volume behind
    /// a concurrency gate of 2, so the mandated work factor is retained.
    /// </summary>
    public const int IterationCount = 210_000;

    /// <summary>
    /// The stored representation is the Base64 string emitted by the framework hasher. The
    /// version marker lives in the first decoded byte, not in the first character of the string.
    /// </summary>
    private const byte IdentityV3Marker = 0x01;

    /// <summary>Matches the persisted column limit so oversized input is rejected without decoding.</summary>
    private const int MaximumHashCharacters = 256;

    private const int MaximumDecodedHashBytes = MaximumHashCharacters / 4 * 3;

    private const string HasherUser = "OpenConnect.Cloud.Local";

    private readonly PasswordHasher<string> _hasher = new(Options.Create(new PasswordHasherOptions
    {
        CompatibilityMode = PasswordHasherCompatibilityMode.IdentityV3,
        IterationCount = IterationCount,
    }));

    private readonly Lazy<string> _dummyHash;

    public CloudLocalPasswordHasher()
    {
        _dummyHash = new Lazy<string>(() => Hash(GenerateUnguessableValue()));
    }

    public string Hash(string password) => _hasher.HashPassword(HasherUser, password);

    public bool Verify(string passwordHash, string password)
    {
        if (!IsVersioned(passwordHash))
            return false;
        try
        {
            var result = _hasher.VerifyHashedPassword(HasherUser, passwordHash, password);
            return result is PasswordVerificationResult.Success or PasswordVerificationResult.SuccessRehashNeeded;
        }
        catch (FormatException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (IndexOutOfRangeException)
        {
            return false;
        }
    }

    public void PerformDummyVerification(string password) =>
        _hasher.VerifyHashedPassword(HasherUser, _dummyHash.Value, password);

    public void Warmup() => _ = _dummyHash.Value;

    /// <summary>
    /// True only when the value decodes as Base64 and begins with the IdentityV3 marker byte.
    /// Oversized values are rejected before decoding.
    /// </summary>
    public static bool IsVersioned(string? passwordHash) =>
        TryDecode(passwordHash, out var decoded) && decoded.Length > 0 && decoded[0] == IdentityV3Marker;

    /// <summary>
    /// Reports whether a stored hash was produced with a different iteration count than the
    /// current configuration, without needing the plaintext. Malformed or legacy values return
    /// <c>true</c> so the caller can replace them on the next successful sign-in.
    /// </summary>
    public bool NeedsRehash(string passwordHash)
    {
        // IdentityV3 layout: [marker 1][prf 4][iterations 4][saltLength 4]...
        // The iteration count therefore starts at byte 5; reading bytes 1..4 would read the PRF.
        if (!TryDecode(passwordHash, out var decoded) || decoded.Length < 9 || decoded[0] != IdentityV3Marker)
            return true;
        var iterations = BinaryPrimitives.ReadInt32BigEndian(decoded.AsSpan(5, 4));
        return iterations != IterationCount;
    }

    private static bool TryDecode(string? passwordHash, out byte[] decoded)
    {
        decoded = [];
        if (string.IsNullOrEmpty(passwordHash) || passwordHash.Length > MaximumHashCharacters)
            return false;
        var buffer = new byte[MaximumDecodedHashBytes];
        if (!Convert.TryFromBase64String(passwordHash, buffer, out var written) || written == 0)
            return false;
        decoded = buffer[..written];
        return true;
    }

    private static string GenerateUnguessableValue() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
}
