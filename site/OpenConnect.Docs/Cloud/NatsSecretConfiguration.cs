using Microsoft.Extensions.Configuration;

namespace OpenConnect.Bootstrap;

/// <summary>Loads the NATS application password from a protected file.</summary>
public static class NatsSecretConfiguration
{
    public static void Add(IConfigurationManager configuration, string? path, string urlKey, string user)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (path is null)
            return;
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new InvalidOperationException("nats_secret_path_invalid");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var bytes = new byte[129];
        var count = 0;
        while (count < bytes.Length)
        {
            var read = stream.Read(bytes, count, bytes.Length - count);
            if (read == 0)
                break;
            count += read;
        }
        if (count is < 1 or > 128 || !ValidToken(user) || bytes.AsSpan(0, count).IndexOfAnyExceptInRange((byte)0x21, (byte)0x7e) >= 0)
            throw new InvalidOperationException("nats_secret_invalid");
        var password = System.Text.Encoding.ASCII.GetString(bytes, 0, count);
        Array.Clear(bytes);
        if (!ValidPassword(password))
            throw new InvalidOperationException("nats_secret_invalid");
        if (!Uri.TryCreate(configuration[urlKey], UriKind.Absolute, out var uri) || uri.Scheme != "nats" ||
            !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new InvalidOperationException("nats_url_invalid");
        var builder = new UriBuilder(uri) { UserName = user, Password = Uri.EscapeDataString(password) };
        configuration.AddInMemoryCollection(new Dictionary<string, string?> { [urlKey] = builder.Uri.AbsoluteUri });
    }

    private static bool ValidToken(string value) => value.Length is > 0 and <= 128 &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-');

    private static bool ValidPassword(string value) => value.Length is > 0 and <= 128 &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || "-._~!@#%+=:".Contains(character));
}
