using Microsoft.Extensions.Configuration;

namespace OpenConnect.Bootstrap;

/// <summary>Loads the internal worker credentials from protected bootstrap files.</summary>
public static class WorkerSecretConfiguration
{
    public static void Add(IConfigurationManager configuration, string? worker, string? scanner, string? signing)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var values = new Dictionary<string, string?>();
        void Read(string? path, string key, bool isSigning = false)
        {
            if (path is null)
                return;
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
                throw new InvalidOperationException("worker_secret_path_invalid");
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var bytes = new byte[1025];
            var count = 0;
            while (count < bytes.Length)
            {
                var read = stream.Read(bytes, count, bytes.Length - count);
                if (read == 0)
                    break;
                count += read;
            }
            if (count is < 12 or > 1024 || bytes.AsSpan(0, count).IndexOfAnyExceptInRange((byte)33, (byte)126) >= 0)
                throw new InvalidOperationException("worker_secret_invalid");
            var value = System.Text.Encoding.ASCII.GetString(bytes, 0, count);
            Array.Clear(bytes);
            if (isSigning && (value.Length is < 64 or > 256 || value.Length % 2 != 0 ||
                              value.Any(c => !char.IsAsciiHexDigitLower(c))))
                throw new InvalidOperationException("worker_secret_invalid");
            values[key] = value;
            if (key == "OPENCONNECT_SCAN_TOKEN")
                values["OpenConnect:SecurityWorker:BearerToken"] = value;
        }
        Read(worker, "OPENCONNECT_WORKER_TOKEN");
        Read(scanner, "OPENCONNECT_SCAN_TOKEN");
        Read(signing, "OPENCONNECT_WORKER_SIGNING_KEY", isSigning: true);
        if (values.Count > 0)
            configuration.AddInMemoryCollection(values);
    }
}
