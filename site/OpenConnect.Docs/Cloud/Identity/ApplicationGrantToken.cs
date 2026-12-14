using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OpenConnect.Docs.Cloud;

internal sealed record ApplicationGrantWire(string Tid, string CloudTenantId, string HostTenantId, string ApplicationId,
    string PrincipalId, string? DeviceId, string Scope, long Exp);

internal static class ApplicationGrantToken
{
    internal static string Sign(byte[] key, ApplicationGrantWire payload)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        byte[]? signature = null;
        try
        {
            var encoded = Encode(bytes);
            signature = HMACSHA256.HashData(key, Encoding.ASCII.GetBytes(encoded));
            return encoded + "." + Encode(signature);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            if (signature is not null)
                CryptographicOperations.ZeroMemory(signature);
        }
    }

    private static string Encode(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
