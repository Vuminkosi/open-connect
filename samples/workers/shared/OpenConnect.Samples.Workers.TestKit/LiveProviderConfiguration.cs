namespace OpenConnect.Samples.Workers.TestKit;

internal static class LiveProviderConfiguration
{
    internal static string? GetApiKey() => ResolveApiKey(
        Environment.GetEnvironmentVariable("OPENCONNECT_LIVEUI_REAL_PROVIDER_API_KEY"),
        Environment.GetEnvironmentVariable("OPENCONNECT_LIVEUI_REAL_PROVIDER_API_KEY_FILE"));

    internal static string? GetWorkerToken() => ResolveApiKey(
        Environment.GetEnvironmentVariable("OPENCONNECT_LIVEUI_WORKER_TOKEN"),
        Environment.GetEnvironmentVariable("OPENCONNECT_LIVEUI_WORKER_TOKEN_FILE"));

    internal static string? ResolveApiKey(string? value, string? file)
    {
        if (!string.IsNullOrEmpty(file))
        {
            if (!string.IsNullOrEmpty(value) || !Path.IsPathFullyQualified(file)) return null;
            try
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (stream.Length > 4096) return null;
                using var reader = new StreamReader(stream, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
                var buffer = new char[4097];
                var length = reader.ReadBlock(buffer, 0, buffer.Length);
                if (length > 4096) return null;
                value = new string(buffer, 0, length).TrimEnd('\r', '\n');
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return null;
            }
        }
        if (string.IsNullOrEmpty(value) || value.Length > 4096 || value.Any(c => c < '!' || c > '~')) return null;
        return value;
    }
}
