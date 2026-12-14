using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using OpenConnect.Persistence.EFCore.Context;

namespace OpenConnect.Docs.AssistantHost.Identity;

// Each operation uses its own context so concurrent requests never share EF state.
internal sealed class EfIdentityRevocationStore(IServiceScopeFactory scopes) : ISharedIdentityRevocationStore
{
    public void RevokeToken(Guid tenantId, string applicationId, string tokenId) =>
        Revoke(tenantId, applicationId, "token", tokenId);

    public void RevokeDevice(Guid tenantId, string applicationId, string deviceId) =>
        Revoke(tenantId, applicationId, "device", deviceId);

    public bool IsRevoked(Guid tenantId, string applicationId, string tokenId, string? deviceId)
    {
        Validate(tenantId, applicationId, tokenId);
        if (deviceId is not null)
            Validate(tenantId, applicationId, deviceId);
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenConnectDbContext>();
        using var command = CreateCommand(db);
        command.CommandText = $"SELECT EXISTS (SELECT 1 FROM {Table(db)} WHERE \"TenantId\" = @tenant AND \"ApplicationId\" = @application AND ((\"Kind\" = 'token' AND \"Id\" = @token) OR (\"Kind\" = 'device' AND \"Id\" = @device)))";
        Add(command, "@tenant", tenantId);
        Add(command, "@application", applicationId);
        Add(command, "@token", tokenId);
        Add(command, "@device", (object?)deviceId ?? DBNull.Value);
        db.Database.OpenConnection();
        var result = command.ExecuteScalar();
        if (result is null or DBNull)
            throw new InvalidOperationException("The identity revocation query returned no result.");
        return Convert.ToBoolean(result, System.Globalization.CultureInfo.InvariantCulture);
    }

    private void Revoke(Guid tenantId, string applicationId, string kind, string id)
    {
        Validate(tenantId, applicationId, id);
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenConnectDbContext>();
        using var command = CreateCommand(db);
        command.CommandText = $"INSERT INTO {Table(db)} (\"TenantId\", \"ApplicationId\", \"Kind\", \"Id\") VALUES (@tenant, @application, @kind, @id) ON CONFLICT (\"TenantId\", \"ApplicationId\", \"Kind\", \"Id\") DO NOTHING";
        Add(command, "@tenant", tenantId);
        Add(command, "@application", applicationId);
        Add(command, "@kind", kind);
        Add(command, "@id", id);
        db.Database.OpenConnection();
        command.ExecuteNonQuery();
    }

    private static DbCommand CreateCommand(OpenConnectDbContext db)
    {
        var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandTimeout = 3;
        return command;
    }

    private static string Table(OpenConnectDbContext db) => db.Database.ProviderName switch
    {
        "Npgsql.EntityFrameworkCore.PostgreSQL" => "openconnect.\"IdentityRevocations\"",
        "Microsoft.EntityFrameworkCore.Sqlite" => "\"IdentityRevocations\"",
        _ => throw new NotSupportedException("The identity revocation database provider is not supported.")
    };

    private static void Add(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    private static void Validate(Guid tenantId, string applicationId, string id)
    {
        if (tenantId == Guid.Empty || string.IsNullOrWhiteSpace(applicationId) || applicationId.Length > 128 ||
            string.IsNullOrWhiteSpace(id) || id.Length > 256)
            throw new ArgumentException("Invalid identity revocation key.");
    }
}
