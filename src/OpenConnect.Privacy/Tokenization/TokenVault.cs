using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace OpenConnect.Privacy.Tokenization;

/// <summary>Encrypted, process-local token vault with automatic expiry eviction and a bounded entry cap. Supply a stable protected key to preserve entries across instances.</summary>
public sealed class TokenVault : ISecretAwareTokenVault, IDisposable
{
    /// <summary>Default maximum number of concurrent entries retained in memory.</summary>
    public const int DefaultMaxEntries = 100_000;

    /// <summary>Default interval between background sweeps that evict expired entries.</summary>
    public static readonly TimeSpan DefaultSweepInterval = TimeSpan.FromMinutes(1);

    private sealed record Entry(byte[] Nonce, byte[] Ciphertext, byte[] Tag, string EntityType, PrivacyScope Scope, DateTimeOffset ExpiresAt);
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly byte[] _key;
    private readonly TimeProvider _timeProvider;
    private readonly int _maxEntries;
    private readonly TimeSpan _sweepInterval;
    private readonly ITimer _sweepTimer;
    private long _nextSweepTicks;
    private int _entryCount;
    private int _disposed;

    /// <summary>Creates an encrypted in-process vault with configurable capacity and eviction sweep interval.</summary>
    /// <param name="key">AES key containing 16, 24, or 32 bytes.</param>
    /// <param name="timeProvider">Optional time source used to determine token expiry and drive eviction sweeps.</param>
    /// <param name="maxEntries">Maximum number of unexpired entries retained before <see cref="StoreAsync"/> fails closed. Must be positive; defaults to <see cref="DefaultMaxEntries"/>.</param>
    /// <param name="sweepInterval">Interval between periodic expiry sweeps. Defaults to <see cref="DefaultSweepInterval"/> when <see langword="null"/>.</param>
    /// <exception cref="ArgumentNullException">The key is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">The key length is not valid for AES.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxEntries"/> or <paramref name="sweepInterval"/> is not positive.</exception>
    public TokenVault(byte[] key, TimeProvider? timeProvider = null, int maxEntries = DefaultMaxEntries, TimeSpan? sweepInterval = null)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length is not (16 or 24 or 32))
            throw new ArgumentException("AES key must be 128, 192, or 256 bits.", nameof(key));
        if (maxEntries <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxEntries), "Maximum vault entries must be positive.");
        var interval = sweepInterval ?? DefaultSweepInterval;
        if (interval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(sweepInterval), "Sweep interval must be positive.");

        _key = key.ToArray();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _maxEntries = maxEntries;
        _sweepInterval = interval;
        _nextSweepTicks = _timeProvider.GetUtcNow().Add(interval).UtcTicks;
        _sweepTimer = _timeProvider.CreateTimer(
            static state => ((TokenVault)state!).SweepExpiredSafe(),
            this,
            interval,
            interval);
    }

    /// <summary>Gets the current number of entries stored in the vault.</summary>
    public int Count => _entries.Count;

    /// <summary>Gets the configured maximum number of entries permitted in the vault.</summary>
    public int MaxEntries => _maxEntries;

    /// <inheritdoc />
    public ValueTask<string> StoreAsync(string value, string entityType, PrivacyScope scope, TimeSpan ttl, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(value);
        ArgumentException.ThrowIfNullOrWhiteSpace(entityType);
        scope.Validate();
        if (ttl <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(ttl));

        var now = _timeProvider.GetUtcNow();
        if (now.UtcTicks >= Volatile.Read(ref _nextSweepTicks))
            SweepExpired(now);

        ReserveSlot(now);

        var token = "[OC_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)) + "]";
        var nonce = RandomNumberGenerator.GetBytes(12);
        var plaintext = Encoding.UTF8.GetBytes(value);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[16];
        var associatedData = Encoding.UTF8.GetBytes(token + "\0" + entityType + "\0" + scope.Tenant + "\0" + scope.Principal + "\0" + scope.Session + "\0" + scope.Purpose);
        try
        {
            using (var aes = new AesGcm(_key, tag.Length))
                aes.Encrypt(nonce, plaintext, ciphertext, tag, associatedData);
        }
        catch
        {
            Interlocked.Decrement(ref _entryCount);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            CryptographicOperations.ZeroMemory(associatedData);
        }

        var entry = new Entry(nonce, ciphertext, tag, entityType, scope, now.Add(ttl));
        if (!_entries.TryAdd(token, entry))
        {
            Interlocked.Decrement(ref _entryCount);
            throw new InvalidOperationException("privacy_token_collision: Generated token already exists in the vault.");
        }

        return ValueTask.FromResult(token);
    }

    /// <inheritdoc />
    public ValueTask<string?> ResolveAsync(string token, PrivacyScope scope, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        scope.Validate();
        if (!_entries.TryGetValue(token, out var entry))
            return ValueTask.FromResult<string?>(null);
        if (entry.ExpiresAt <= _timeProvider.GetUtcNow())
        {
            TryRemoveEntry(token, entry);
            return ValueTask.FromResult<string?>(null);
        }
        if (entry.Scope != scope)
            return ValueTask.FromResult<string?>(null);
        var plaintext = new byte[entry.Ciphertext.Length];
        var associatedData = Encoding.UTF8.GetBytes(token + "\0" + entry.EntityType + "\0" + scope.Tenant + "\0" + scope.Principal + "\0" + scope.Session + "\0" + scope.Purpose);
        try
        {
            using var aes = new AesGcm(_key, entry.Tag.Length);
            aes.Decrypt(entry.Nonce, entry.Ciphertext, entry.Tag, plaintext, associatedData);
            return ValueTask.FromResult<string?>(Encoding.UTF8.GetString(plaintext));
        }
        catch (CryptographicException) { return ValueTask.FromResult<string?>(null); }
        finally { CryptographicOperations.ZeroMemory(plaintext); CryptographicOperations.ZeroMemory(associatedData); }
    }

    /// <summary>Returns whether the token belongs to a secret/credential entity type within the supplied scope.</summary>
    public bool IsSecretToken(string token, PrivacyScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(token))
            return false;
        if (!_entries.TryGetValue(token, out var entry))
            return false;
        if (entry.ExpiresAt <= _timeProvider.GetUtcNow())
        {
            TryRemoveEntry(token, entry);
            return false;
        }
        if (entry.Scope != scope)
            return false;
        return Worker.TextOverlapResolver.IsSecretCategory(entry.EntityType);
    }

    /// <summary>Removes all expired entries from the vault and returns the number of entries evicted.</summary>
    public int PurgeExpired()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return 0;
        return SweepExpired(_timeProvider.GetUtcNow());
    }

    private void ReserveSlot(DateTimeOffset now)
    {
        var sweptForCapacity = false;
        while (true)
        {
            var current = Volatile.Read(ref _entryCount);
            if (current >= _maxEntries)
            {
                if (!sweptForCapacity)
                {
                    sweptForCapacity = true;
                    if (SweepExpired(now) > 0)
                        continue;
                }
                throw new InvalidOperationException("privacy_token_vault_capacity_exceeded: Token vault maximum entry count reached.");
            }
            if (Interlocked.CompareExchange(ref _entryCount, current + 1, current) == current)
                return;
        }
    }

    private void SweepExpiredSafe()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        try
        {
            SweepExpired(_timeProvider.GetUtcNow());
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private int SweepExpired(DateTimeOffset now)
    {
        Volatile.Write(ref _nextSweepTicks, now.Add(_sweepInterval).UtcTicks);
        var removed = 0;
        foreach (var pair in _entries)
        {
            if (pair.Value.ExpiresAt <= now && TryRemoveEntry(pair.Key, pair.Value))
                removed++;
        }
        return removed;
    }

    private bool TryRemoveEntry(string token, Entry entry)
    {
        if (_entries.TryRemove(new KeyValuePair<string, Entry>(token, entry)))
        {
            Interlocked.Decrement(ref _entryCount);
            return true;
        }
        return false;
    }

    /// <summary>Stops the eviction timer, clears retained entries, and zeroes the in-memory encryption key.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _sweepTimer.Dispose();
        _entries.Clear();
        Volatile.Write(ref _entryCount, 0);
        CryptographicOperations.ZeroMemory(_key);
    }
}
