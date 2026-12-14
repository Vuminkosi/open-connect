using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Maui.Devices;
using Microsoft.Maui.Storage;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Client.Messaging;
using MessagingDevicePlatform = OpenConnect.Abstractions.Messaging.DevicePlatform;

namespace OpenConnect.Samples.Mobile.Services.SecureStorage;

/// <summary>
/// Profile-namespaced MAUI SecureStorage adapter.
/// Secret credentials are stored exclusively under <c>oc.imsg.cred.{profileId}</c> in platform
/// keystore/Keychain (MAUI SecureStorage); non-secret profile metadata is stored separately
/// in Preferences. Fails closed on SecureStorage errors.
/// </summary>
public sealed class MauiSecureProfileStorage : IMessagingProfileStorage
{
    private const string IndexKey = "oc.imsg.profile.index";
    private const string ActiveKey = "oc.imsg.profile.active";
    private const string MetaPrefix = "oc.imsg.meta.";
    private const string CredPrefix = "oc.imsg.cred.";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public ValueTask<IReadOnlyList<MessagingProfileRecord>> ListProfilesAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var ids = LoadIndex();
        var list = new List<MessagingProfileRecord>(ids.Count);
        foreach (var id in ids)
        {
            var raw = Preferences.Default.Get<string?>(MetaPrefix + id, null);
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var record = JsonSerializer.Deserialize<MessagingProfileRecord>(raw, JsonOptions);
            if (record is not null)
            {
                list.Add(record);
            }
        }

        IReadOnlyList<MessagingProfileRecord> ordered = list
            .OrderBy(p => p.CompanyDisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return ValueTask.FromResult(ordered);
    }

    public ValueTask<MessagingProfileRecord?> GetProfileAsync(string profileId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var raw = Preferences.Default.Get<string?>(MetaPrefix + profileId, null);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return ValueTask.FromResult<MessagingProfileRecord?>(null);
        }

        return ValueTask.FromResult(JsonSerializer.Deserialize<MessagingProfileRecord>(raw, JsonOptions));
    }

    public ValueTask SaveProfileAsync(MessagingProfileRecord profile, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var ids = LoadIndex();
        if (!ids.Contains(profile.Identity.ProfileId, StringComparer.Ordinal))
        {
            ids.Add(profile.Identity.ProfileId);
            SaveIndex(ids);
        }

        Preferences.Default.Set(MetaPrefix + profile.Identity.ProfileId, JsonSerializer.Serialize(profile, JsonOptions));
        return ValueTask.CompletedTask;
    }

    public ValueTask DeleteProfileAsync(string profileId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var ids = LoadIndex();
        ids.RemoveAll(id => string.Equals(id, profileId, StringComparison.Ordinal));
        SaveIndex(ids);
        Preferences.Default.Remove(MetaPrefix + profileId);
        Microsoft.Maui.Storage.SecureStorage.Default.Remove(CredPrefix + profileId);
        if (string.Equals(Preferences.Default.Get<string?>(ActiveKey, null), profileId, StringComparison.Ordinal))
        {
            Preferences.Default.Remove(ActiveKey);
        }

        return ValueTask.CompletedTask;
    }

    public async ValueTask<MessagingProfileCredentials?> GetCredentialsAsync(string profileId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var raw = await Microsoft.Maui.Storage.SecureStorage.Default.GetAsync(CredPrefix + profileId).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return JsonSerializer.Deserialize<MessagingProfileCredentials>(raw, JsonOptions);
    }

    public async ValueTask SaveCredentialsAsync(string profileId, MessagingProfileCredentials credentials, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var json = JsonSerializer.Serialize(credentials, JsonOptions);
        await Microsoft.Maui.Storage.SecureStorage.Default.SetAsync(CredPrefix + profileId, json).ConfigureAwait(false);
    }

    public ValueTask DeleteCredentialsAsync(string profileId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Microsoft.Maui.Storage.SecureStorage.Default.Remove(CredPrefix + profileId);
        return ValueTask.CompletedTask;
    }

    public ValueTask<string?> GetActiveProfileIdAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Preferences.Default.Get<string?>(ActiveKey, null));
    }

    public ValueTask SetActiveProfileIdAsync(string? profileId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(profileId))
        {
            Preferences.Default.Remove(ActiveKey);
        }
        else
        {
            Preferences.Default.Set(ActiveKey, profileId);
        }

        return ValueTask.CompletedTask;
    }

    private static List<string> LoadIndex()
    {
        var raw = Preferences.Default.Get<string?>(IndexKey, null);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        return JsonSerializer.Deserialize<List<string>>(raw, JsonOptions) ?? [];
    }

    private static void SaveIndex(List<string> ids) =>
        Preferences.Default.Set(IndexKey, JsonSerializer.Serialize(ids, JsonOptions));
}

/// <summary>Per-profile AES-256-GCM encrypted local cache (no plaintext SQLite or localStorage).</summary>
public interface IEncryptedProfileCache
{
    ValueTask WriteEncryptedAsync(string profileId, string cacheKey, ReadOnlyMemory<byte> plaintext, CancellationToken cancellationToken = default);
    ValueTask<byte[]?> ReadDecryptedAsync(string profileId, string cacheKey, CancellationToken cancellationToken = default);
    ValueTask WipeProfileCacheAsync(string profileId, CancellationToken cancellationToken = default);
}

public sealed class MauiEncryptedProfileCache : IEncryptedProfileCache
{
    private const string CacheKeyPrefix = "oc.imsg.cachekey.";
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _profileLocks = new(StringComparer.Ordinal);

    public async ValueTask WriteEncryptedAsync(string profileId, string cacheKey, ReadOnlyMemory<byte> plaintext, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileId);
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheKey);
        cancellationToken.ThrowIfCancellationRequested();

        var gate = GetProfileGate(profileId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        byte[]? key = null;
        string? tempPath = null;
        try
        {
            key = await GetOrCreateProfileKeyUnsafeAsync(profileId).ConfigureAwait(false);
            var nonce = RandomNumberGenerator.GetBytes(12);
            var ciphertext = new byte[plaintext.Length];
            var tag = new byte[16];
            var aad = Encoding.UTF8.GetBytes($"{profileId}:{cacheKey}");

            using (var aes = new AesGcm(key, 16))
            {
                aes.Encrypt(nonce, plaintext.Span, ciphertext, tag, aad);
            }

            var path = GetCacheFilePath(profileId, cacheKey);
            var directory = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(directory);

            var payload = new byte[12 + 16 + ciphertext.Length];
            Buffer.BlockCopy(nonce, 0, payload, 0, 12);
            Buffer.BlockCopy(tag, 0, payload, 12, 16);
            Buffer.BlockCopy(ciphertext, 0, payload, 28, ciphertext.Length);

            // Atomic write: write to sibling temp file, then replace target.
            tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await File.WriteAllBytesAsync(tempPath, payload, cancellationToken).ConfigureAwait(false);
            File.Move(tempPath, path, overwrite: true);
            tempPath = null;
        }
        finally
        {
            if (key is not null)
            {
                CryptographicOperations.ZeroMemory(key);
            }

            if (tempPath is not null && File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch
                {
                    // Best-effort cleanup of orphaned temp file.
                }
            }

            gate.Release();
        }
    }

    public async ValueTask<byte[]?> ReadDecryptedAsync(string profileId, string cacheKey, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileId);
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheKey);
        cancellationToken.ThrowIfCancellationRequested();

        var gate = GetProfileGate(profileId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        byte[]? key = null;
        try
        {
            var path = GetCacheFilePath(profileId, cacheKey);
            if (!File.Exists(path))
            {
                return null;
            }

            var keyRaw = await Microsoft.Maui.Storage.SecureStorage.Default.GetAsync(CacheKeyPrefix + profileId).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(keyRaw))
            {
                return null;
            }

            key = Convert.FromBase64String(keyRaw);
            var payload = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
            return DecryptPayload(key, payload, profileId, cacheKey);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or IOException)
        {
            // Fail closed on tampered/corrupted encrypted cache entries rather than returning bad data.
            return null;
        }
        finally
        {
            if (key is not null)
            {
                CryptographicOperations.ZeroMemory(key);
            }

            gate.Release();
        }
    }

    public async ValueTask WipeProfileCacheAsync(string profileId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileId);
        cancellationToken.ThrowIfCancellationRequested();

        var gate = GetProfileGate(profileId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Microsoft.Maui.Storage.SecureStorage.Default.Remove(CacheKeyPrefix + profileId);
            var dir = Path.Combine(FileSystem.Current.CacheDirectory, "oc-imsg", Sanitize(profileId));
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private SemaphoreSlim GetProfileGate(string profileId) =>
        _profileLocks.GetOrAdd(profileId, static _ => new SemaphoreSlim(1, 1));

    private static byte[]? DecryptPayload(byte[] key, byte[] payload, string profileId, string cacheKey)
    {
        if (payload.Length < 28)
        {
            return null;
        }

        var nonce = payload.AsSpan(0, 12);
        var tag = payload.AsSpan(12, 16);
        var ciphertext = payload.AsSpan(28);
        var plaintext = new byte[ciphertext.Length];
        var aad = Encoding.UTF8.GetBytes($"{profileId}:{cacheKey}");

        using var aes = new AesGcm(key, 16);
        aes.Decrypt(nonce, ciphertext, tag, plaintext, aad);
        return plaintext;
    }

    private static async ValueTask<byte[]> GetOrCreateProfileKeyUnsafeAsync(string profileId)
    {
        var existing = await Microsoft.Maui.Storage.SecureStorage.Default.GetAsync(CacheKeyPrefix + profileId).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(existing))
        {
            return Convert.FromBase64String(existing);
        }

        var key = RandomNumberGenerator.GetBytes(32);
        await Microsoft.Maui.Storage.SecureStorage.Default.SetAsync(CacheKeyPrefix + profileId, Convert.ToBase64String(key)).ConfigureAwait(false);
        return key;
    }

    private static string GetCacheFilePath(string profileId, string cacheKey) =>
        Path.Combine(FileSystem.Current.CacheDirectory, "oc-imsg", Sanitize(profileId), Sanitize(cacheKey) + ".enc");

    private static string Sanitize(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}

/// <summary>Device ECDSA P-256 identity metadata stored in platform SecureStorage.</summary>
public sealed record MobileDeviceIdentity(
    DeviceId DeviceId,
    string PublicKeySpkiBase64,
    string DeviceDisplayName,
    MessagingDevicePlatform Platform);

/// <summary>Manages the mobile device's ECDSA P-256 proof-of-possession keypair in platform SecureStorage.</summary>
public interface IMobileDeviceIdentityService
{
    ValueTask<MobileDeviceIdentity> GetOrCreateIdentityAsync(CancellationToken cancellationToken = default);
    ValueTask<byte[]> SignProofOfPossessionAsync(ReadOnlyMemory<byte> challenge, CancellationToken cancellationToken = default);
    byte[] BuildClaimChallengeBytes(EnrollmentId enrollmentId, string plaintextEnrollmentToken, DeviceId deviceId);
}

public sealed class MauiDeviceIdentityService : IMobileDeviceIdentityService
{
    private const string DeviceIdKey = "oc.imsg.device.id";
    private const string PublicKeyStorageKey = "oc.imsg.device.pub.spki";
    private const string PrivateKeyStorageKey = "oc.imsg.device.priv.pkcs8";

    private readonly SemaphoreSlim _identityGate = new(1, 1);

    public async ValueTask<MobileDeviceIdentity> GetOrCreateIdentityAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await _identityGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var storedDeviceId = await Microsoft.Maui.Storage.SecureStorage.Default.GetAsync(DeviceIdKey).ConfigureAwait(false);
            var storedPub = await Microsoft.Maui.Storage.SecureStorage.Default.GetAsync(PublicKeyStorageKey).ConfigureAwait(false);
            var storedPriv = await Microsoft.Maui.Storage.SecureStorage.Default.GetAsync(PrivateKeyStorageKey).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(storedDeviceId)
                && TryParseUlid(storedDeviceId, out var parsedUlid)
                && !string.IsNullOrWhiteSpace(storedPub)
                && !string.IsNullOrWhiteSpace(storedPriv))
            {
                return new MobileDeviceIdentity(
                    new DeviceId(parsedUlid),
                    storedPub,
                    ResolveDeviceDisplayName(),
                    ResolveDevicePlatform());
            }

            var newDeviceId = new DeviceId(Ulid.NewUlid());
            using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var spki = ecdsa.ExportSubjectPublicKeyInfo();
            var pkcs8 = ecdsa.ExportPkcs8PrivateKey();
            try
            {
                var pubBase64 = Convert.ToBase64String(spki);
                var privBase64 = Convert.ToBase64String(pkcs8);

                await Microsoft.Maui.Storage.SecureStorage.Default.SetAsync(DeviceIdKey, newDeviceId.Value.ToString()).ConfigureAwait(false);
                await Microsoft.Maui.Storage.SecureStorage.Default.SetAsync(PublicKeyStorageKey, pubBase64).ConfigureAwait(false);
                await Microsoft.Maui.Storage.SecureStorage.Default.SetAsync(PrivateKeyStorageKey, privBase64).ConfigureAwait(false);

                return new MobileDeviceIdentity(
                    newDeviceId,
                    pubBase64,
                    ResolveDeviceDisplayName(),
                    ResolveDevicePlatform());
            }
            finally
            {
                CryptographicOperations.ZeroMemory(pkcs8);
            }
        }
        finally
        {
            _identityGate.Release();
        }
    }

    public async ValueTask<byte[]> SignProofOfPossessionAsync(ReadOnlyMemory<byte> challenge, CancellationToken cancellationToken = default)
    {
        if (challenge.IsEmpty)
        {
            throw new ArgumentException("Challenge payload cannot be empty.", nameof(challenge));
        }

        cancellationToken.ThrowIfCancellationRequested();
        await GetOrCreateIdentityAsync(cancellationToken).ConfigureAwait(false);

        var privBase64 = await Microsoft.Maui.Storage.SecureStorage.Default.GetAsync(PrivateKeyStorageKey).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(privBase64))
        {
            throw new InvalidOperationException("Device private key is unavailable in platform SecureStorage.");
        }

        var pkcs8 = Convert.FromBase64String(privBase64);
        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportPkcs8PrivateKey(pkcs8, out _);
            return ecdsa.SignData(challenge.Span, HashAlgorithmName.SHA256);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pkcs8);
        }
    }

    public byte[] BuildClaimChallengeBytes(EnrollmentId enrollmentId, string plaintextEnrollmentToken, DeviceId deviceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(plaintextEnrollmentToken);
        var tokenHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(plaintextEnrollmentToken))).ToLowerInvariant();
        var input = $"openconnect.enrollment.claim.v1|{enrollmentId.Value}|{tokenHash}|{deviceId.Value}";
        return SHA256.HashData(Encoding.UTF8.GetBytes(input));
    }

    private static bool TryParseUlid(string value, out Ulid result)
    {
        try
        {
            result = Ulid.Parse(value);
            return true;
        }
        catch
        {
            result = default;
            return false;
        }
    }

    private static string ResolveDeviceDisplayName()
    {
        var manufacturer = DeviceInfo.Current.Manufacturer?.Trim();
        var model = DeviceInfo.Current.Model?.Trim();
        var combined = string.Join(" ", new[] { manufacturer, model }.Where(s => !string.IsNullOrWhiteSpace(s)));
        return string.IsNullOrWhiteSpace(combined) ? "OpenConnect Mobile Device" : combined;
    }

    private static MessagingDevicePlatform ResolveDevicePlatform()
    {
        var platform = DeviceInfo.Current.Platform;
        if (platform == Microsoft.Maui.Devices.DevicePlatform.Android)
        {
            return MessagingDevicePlatform.Android;
        }

        if (platform == Microsoft.Maui.Devices.DevicePlatform.iOS)
        {
            return MessagingDevicePlatform.Ios;
        }

        if (platform == Microsoft.Maui.Devices.DevicePlatform.WinUI)
        {
            return MessagingDevicePlatform.Desktop;
        }

        return MessagingDevicePlatform.Other;
    }
}
