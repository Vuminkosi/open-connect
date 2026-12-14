using Microsoft.Extensions.Configuration;

namespace OpenConnect.Bootstrap;

/// <summary>Loads the scoped object-storage identity from protected files.</summary>
public static class MinioSecretConfiguration
{
    public static void Add(IConfigurationManager configuration, string? accessPath, string? secretPath)
        => Load(configuration, accessPath, secretPath, "OpenConnect:Storage:Minio");

    public static void AddMessaging(IConfigurationManager configuration, string? accessPath, string? secretPath)
        => Load(configuration, accessPath, secretPath, "OpenConnect:Messaging:Attachments:Minio");

    private static void Load(IConfigurationManager configuration, string? accessPath, string? secretPath, string prefix)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (accessPath is null && secretPath is null)
            return;
        string Read(string? path, int minimum)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
                throw new InvalidOperationException("minio_secret_path_invalid");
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
            if (count < minimum || count > 128 || bytes.AsSpan(0, count).IndexOfAnyExceptInRange((byte)33, (byte)126) >= 0)
                throw new InvalidOperationException("minio_secret_invalid");
            var value = System.Text.Encoding.ASCII.GetString(bytes, 0, count);
            Array.Clear(bytes);
            return value;
        }
        var access = Read(accessPath, 3);
        var secret = Read(secretPath, 8);
        if (access == secret)
            throw new InvalidOperationException("minio_secret_invalid");
        configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"{prefix}:AccessKey"] = access,
            [$"{prefix}:SecretKey"] = secret
        });
    }
}
