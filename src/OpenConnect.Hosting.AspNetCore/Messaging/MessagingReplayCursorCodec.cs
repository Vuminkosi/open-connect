using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;

namespace OpenConnect.Hosting.AspNetCore.Messaging;

// Versioned, scoped positions for independently sequenced conversations. The cursor is authenticated,
// not encrypted: callers must not put message content or secrets in its position map.
internal sealed class MessagingReplayCursorCodec
{
    internal const int MaxConversations = 100;
    private const int MaxCursorLength = 8192;
    private readonly string _keyId;
    private readonly Dictionary<string, byte[]> _keys = new(StringComparer.Ordinal);

    internal MessagingReplayCursorCodec(byte[] signingKey) : this("v1", signingKey, new Dictionary<string, byte[]>())
    {
    }

    internal MessagingReplayCursorCodec(string keyId, byte[] signingKey, IReadOnlyDictionary<string, byte[]> previousKeys)
    {
        if (!ValidKeyId(keyId) || signingKey is not { Length: >= 32 } || previousKeys.Count > 8)
            throw new ArgumentException("Invalid replay signing key configuration.");
        _keyId = keyId;
        _keys.Add(keyId, [.. signingKey]);
        foreach (var (previousId, previousKey) in previousKeys)
        {
            if (!ValidKeyId(previousId) || previousKey is not { Length: >= 32 } || !_keys.TryAdd(previousId, [.. previousKey]))
                throw new ArgumentException("Invalid replay signing key configuration.");
        }
    }

    internal string Encode(TenantId tenant, string application, PrincipalId principal, DeviceId? device, IReadOnlyDictionary<string, long> positions)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(application);
        if (!ValidPositions(positions))
            throw new ArgumentException("Invalid or oversized replay positions.", nameof(positions));
        var ordered = new SortedDictionary<string, long>(StringComparer.Ordinal);
        foreach (var position in positions)
            ordered.Add(position.Key, position.Value);
        var payload = JsonSerializer.SerializeToUtf8Bytes(new CursorPayload(1, tenant.Value.ToString(), application, principal.Value.ToString(), device?.Value.ToString(), ordered));
        var signed = $"{_keyId}.{Base64Url(payload)}";
        var result = $"{signed}.{Base64Url(HMACSHA256.HashData(_keys[_keyId], Encoding.ASCII.GetBytes(signed)))}";
        if (result.Length > MaxCursorLength)
            throw new ArgumentException("Replay cursor exceeds the supported size.", nameof(positions));
        return result;
    }

    internal bool TryDecode(string cursor, TenantId tenant, string application, PrincipalId principal, DeviceId? device, out IReadOnlyDictionary<string, long> positions)
    {
        positions = new Dictionary<string, long>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(cursor) || cursor.Length > MaxCursorLength)
            return false;
        var parts = cursor.Split('.');
        if (parts.Length != 3 || !_keys.TryGetValue(parts[0], out var key) ||
            !TryDecodeBase64(parts[1], out var payload) || !TryDecodeBase64(parts[2], out var signature))
            return false;
        var mac = HMACSHA256.HashData(key, Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"));
        if (signature.Length != mac.Length || !CryptographicOperations.FixedTimeEquals(signature, mac))
            return false;
        try
        {
            var value = JsonSerializer.Deserialize<CursorPayload>(payload);
            if (value is null || value.Version != 1 || value.Tenant != tenant.Value.ToString() || value.Application != application ||
                value.Principal != principal.Value.ToString() || value.Device != device?.Value.ToString() || !ValidPositions(value.Positions))
                return false;
            positions = value.Positions;
            return true;
        }
        catch (JsonException) { return false; }
    }

    private static bool ValidKeyId(string? value) => value is { Length: > 0 and <= 32 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static bool ValidPositions(IReadOnlyDictionary<string, long>? positions) => positions is not null && positions.Count <= MaxConversations &&
        positions.All(pair => IsCanonicalId(pair.Key) && pair.Value >= 0);

    private static bool IsCanonicalId(string value)
    {
        try
        { return Ulid.Parse(value).ToString() == value; }
        catch (FormatException) { return false; }
        catch (ArgumentException) { return false; }
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static bool TryDecodeBase64(string value, out byte[] bytes)
    {
        bytes = [];
        if (value.Length % 4 == 1)
            return false;
        try
        {
            bytes = Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/') + new string('=', (4 - value.Length % 4) % 4));
            return true;
        }
        catch (FormatException) { return false; }
    }

    private sealed record CursorPayload(int Version, string Tenant, string Application, string Principal, string? Device, SortedDictionary<string, long> Positions);
}
