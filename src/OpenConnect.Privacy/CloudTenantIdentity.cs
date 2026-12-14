using OpenConnect.Abstractions;

namespace OpenConnect.Privacy;

/// <summary>Provides the tenant identity representation required for Cloud privacy evidence reporting.</summary>
public static class CloudTenantIdentity
{
    /// <summary>Converts a nonempty Cloud tenant GUID to the equivalent host tenant ULID.</summary>
    public static TenantId ToHostTenantId(Guid cloudTenantId)
    {
        if (cloudTenantId == Guid.Empty)
            throw new ArgumentException("A Cloud tenant ID is required.", nameof(cloudTenantId));
        UInt128 number = 0;
        foreach (var item in cloudTenantId.ToByteArray(bigEndian: true))
            number = (number << 8) | item;
        Span<char> encoded = stackalloc char[26];
        const string alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
        for (var index = encoded.Length - 1; index >= 0; index--)
        { encoded[index] = alphabet[(int)(number & 31)]; number >>= 5; }
        return new TenantId(Ulid.Parse(new string(encoded)));
    }

    /// <summary>Converts a nonempty host tenant ULID to its equivalent Cloud tenant GUID.</summary>
    public static Guid ToCloudTenantId(TenantId hostTenantId)
    {
        if (hostTenantId == default)
            throw new ArgumentException("A host tenant ID is required.", nameof(hostTenantId));
        const string alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
        var encoded = hostTenantId.Value.ToString();
        UInt128 number = 0;
        foreach (var character in encoded)
        {
            var digit = alphabet.IndexOf(character);
            if (digit < 0)
                throw new ArgumentException("The host tenant ID is invalid.", nameof(hostTenantId));
            number = (number << 5) | (uint)digit;
        }
        Span<byte> bytes = stackalloc byte[16];
        for (var index = bytes.Length - 1; index >= 0; index--)
        { bytes[index] = (byte)(number & 255); number >>= 8; }
        return new Guid(bytes, bigEndian: true);
    }
}
