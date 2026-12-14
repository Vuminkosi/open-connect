using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using OpenConnect.Abstractions.Persistence;

namespace OpenConnect.Privacy.Tokenization;

/// <summary>
/// Durable AES-GCM encrypted <see cref="ITokenVault"/> backed by <see cref="IPrivacyTokenVault"/> (e.g. EF Core).
/// Supports versioned key rotation, strict tenant/principal/session/purpose AAD binding, expiry enforcement,
/// and survives host restarts when configured with a stable protected key ring.
/// </summary>
public sealed class DurableTokenVault : ITokenVault, IDisposable
{
    private const byte EnvelopeFormatVersion = 1;
    private const int NonceSize = 12;
    private const int TagSize = 16;

    private readonly IPrivacyTokenVault _store;
    private readonly string _activeKeyVersion;
    private readonly Dictionary<string, byte[]> _keys;
    private readonly TimeProvider _timeProvider;
    private bool _disposed;

    /// <summary>Creates a durable encrypted token vault with a single active key version.</summary>
    public DurableTokenVault(
        IPrivacyTokenVault store,
        byte[] key,
        string keyVersion)
        : this(store, new Dictionary<string, byte[]>(StringComparer.Ordinal) { [keyVersion] = key ?? throw new ArgumentNullException(nameof(key)) }, keyVersion, null)
    {
    }

    /// <summary>Creates a durable encrypted token vault with a versioned key ring for zero-downtime key rotation.</summary>
    public DurableTokenVault(
        IPrivacyTokenVault store,
        IReadOnlyDictionary<string, byte[]> keyRing,
        string activeKeyVersion,
        TimeProvider? timeProvider = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        ArgumentNullException.ThrowIfNull(keyRing);
        ArgumentException.ThrowIfNullOrWhiteSpace(activeKeyVersion);
        if (!keyRing.ContainsKey(activeKeyVersion))
            throw new ArgumentException($"Active key version '{activeKeyVersion}' is not present in the key ring.", nameof(activeKeyVersion));

        _keys = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (version, rawKey) in keyRing)
        {
            if (string.IsNullOrWhiteSpace(version) || Encoding.UTF8.GetByteCount(version) > 64)
                throw new ArgumentException("Key version must be 1-64 UTF-8 bytes.", nameof(keyRing));
            if (rawKey is null || rawKey.Length is not (16 or 24 or 32))
                throw new ArgumentException("AES key must be 128, 192, or 256 bits.", nameof(keyRing));
            _keys[version] = rawKey.ToArray();
        }

        _activeKeyVersion = activeKeyVersion;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public async ValueTask<string> StoreAsync(
        string value,
        string entityType,
        PrivacyScope scope,
        TimeSpan ttl,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(value);
        ArgumentException.ThrowIfNullOrWhiteSpace(entityType);
        scope.Validate();
        if (ttl <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(ttl));

        var token = "[OC_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)) + "]";
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var plaintext = Encoding.UTF8.GetBytes(value);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[TagSize];
        var aad = BuildAad(_activeKeyVersion, token, entityType, scope);

        try
        {
            using var aes = new AesGcm(_keys[_activeKeyVersion], TagSize);
            aes.Encrypt(nonce, plaintext, ciphertext, tag, aad);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            CryptographicOperations.ZeroMemory(aad);
        }

        var envelope = PackEnvelope(_activeKeyVersion, nonce, tag, ciphertext);
        var expiresAt = _timeProvider.GetUtcNow().Add(ttl);
        var binding = new PrivacyTokenBinding(
            TokenId: token,
            TenantId: scope.Tenant,
            PrincipalOrWorkloadScope: FormatScopeKey(scope),
            SessionId: scope.Session,
            EntityType: entityType,
            EncryptedValue: envelope,
            ExpiresAt: expiresAt);

        await _store.StoreAsync(binding, cancellationToken).ConfigureAwait(false);
        return token;
    }

    /// <inheritdoc />
    public async ValueTask<string?> ResolveAsync(
        string token,
        PrivacyScope scope,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(scope);
        scope.Validate();
        if (string.IsNullOrWhiteSpace(token))
            return null;

        var binding = await _store.GetAsync(
            token,
            scope.Tenant,
            FormatScopeKey(scope),
            scope.Session,
            cancellationToken).ConfigureAwait(false);

        if (binding is null || binding.ExpiresAt <= _timeProvider.GetUtcNow())
            return null;

        return DecryptEnvelope(binding.EncryptedValue, token, binding.EntityType, scope);
    }

    private string? DecryptEnvelope(byte[] encryptedValue, string token, string entityType, PrivacyScope scope)
    {
        if (!TryUnpackEnvelope(encryptedValue, out var keyVersion, out var nonce, out var tag, out var ciphertext))
            return null;

        if (!_keys.TryGetValue(keyVersion, out var key))
            return null;

        var plaintext = new byte[ciphertext.Length];
        var aad = BuildAad(keyVersion, token, entityType, scope);
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, aad);
            return Encoding.UTF8.GetString(plaintext);
        }
        catch (CryptographicException)
        {
            return null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            CryptographicOperations.ZeroMemory(aad);
        }
    }

    /// <summary>Deletes expired token bindings from the underlying durable store.</summary>
    public Task PurgeExpiredAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _store.DeleteExpiredAsync(_timeProvider.GetUtcNow(), cancellationToken);
    }

    /// <summary>Zeroes all in-memory key material.</summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        foreach (var key in _keys.Values)
            CryptographicOperations.ZeroMemory(key);
        _keys.Clear();
    }

    private static string FormatScopeKey(PrivacyScope scope) =>
        $"{scope.Principal.Value}|{scope.Purpose}";

    private static byte[] BuildAad(string keyVersion, string token, string entityType, PrivacyScope scope) =>
        Encoding.UTF8.GetBytes($"{keyVersion}\0{token}\0{entityType}\0{scope.Tenant}\0{scope.Principal}\0{scope.Session}\0{scope.Purpose}");

    private static byte[] PackEnvelope(string keyVersion, byte[] nonce, byte[] tag, byte[] ciphertext)
    {
        var versionBytes = Encoding.UTF8.GetBytes(keyVersion);
        var result = new byte[1 + 2 + versionBytes.Length + NonceSize + TagSize + ciphertext.Length];
        var offset = 0;
        result[offset++] = EnvelopeFormatVersion;
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(offset, 2), (ushort)versionBytes.Length);
        offset += 2;
        Buffer.BlockCopy(versionBytes, 0, result, offset, versionBytes.Length);
        offset += versionBytes.Length;
        Buffer.BlockCopy(nonce, 0, result, offset, NonceSize);
        offset += NonceSize;
        Buffer.BlockCopy(tag, 0, result, offset, TagSize);
        offset += TagSize;
        Buffer.BlockCopy(ciphertext, 0, result, offset, ciphertext.Length);
        return result;
    }

    private static bool TryUnpackEnvelope(
        byte[] envelope,
        out string keyVersion,
        out ReadOnlySpan<byte> nonce,
        out ReadOnlySpan<byte> tag,
        out ReadOnlySpan<byte> ciphertext)
    {
        keyVersion = string.Empty;
        nonce = default;
        tag = default;
        ciphertext = default;

        if (envelope is null || envelope.Length < 1 + 2 + NonceSize + TagSize)
            return false;
        if (envelope[0] != EnvelopeFormatVersion)
            return false;

        var versionLen = BinaryPrimitives.ReadUInt16BigEndian(envelope.AsSpan(1, 2));
        if (versionLen == 0 || versionLen > 64 || 3 + versionLen + NonceSize + TagSize > envelope.Length)
            return false;

        keyVersion = Encoding.UTF8.GetString(envelope, 3, versionLen);
        var offset = 3 + versionLen;
        nonce = envelope.AsSpan(offset, NonceSize);
        offset += NonceSize;
        tag = envelope.AsSpan(offset, TagSize);
        offset += TagSize;
        ciphertext = envelope.AsSpan(offset);
        return true;
    }
}
