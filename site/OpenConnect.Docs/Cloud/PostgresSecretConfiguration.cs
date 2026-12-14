using System.Text;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace OpenConnect.Bootstrap;

/// <summary>Loads a persistent bootstrap password without putting it in Compose environment values.</summary>
public static class PostgresSecretConfiguration
{
    public static void Add(IConfigurationManager configuration, string? path, string connectionKey)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (path is null)
            return;
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new InvalidOperationException("postgres_secret_path_invalid");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var bytes = new byte[4097];
        var count = 0;
        while (count < bytes.Length)
        {
            var read = stream.Read(bytes, count, bytes.Length - count);
            if (read == 0)
                break;
            count += read;
        }
        if (count is < 1 or > 4096)
            throw new InvalidOperationException("postgres_secret_invalid");
        string password;
        try
        { password = new UTF8Encoding(false, true).GetString(bytes, 0, count); }
        catch (DecoderFallbackException) { throw new InvalidOperationException("postgres_secret_invalid"); }
        finally { Array.Clear(bytes); }
        if (password.Any(character => character < 33 || character == 127))
            throw new InvalidOperationException("postgres_secret_invalid");
        var current = configuration[connectionKey];
        if (string.IsNullOrWhiteSpace(current))
            throw new InvalidOperationException("postgres_connection_missing");
        var builder = new NpgsqlConnectionStringBuilder(current) { Password = password };
        configuration.AddInMemoryCollection(new Dictionary<string, string?> { [connectionKey] = builder.ConnectionString });
    }
}
