using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using OpenConnect.Persistence.EFCore.Context;
using Xunit;

namespace OpenConnect.Docs.AssistantHost.Tests;

public sealed class ApplicationMigrationPostgresFactAttribute : FactAttribute
{
    public ApplicationMigrationPostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OPENCONNECT_TEST_APPLICATION_POSTGRES_ADMIN")))
            Skip = "Set OPENCONNECT_TEST_APPLICATION_POSTGRES_ADMIN to a disposable PostgreSQL server with CREATE DATABASE permission.";
    }
}

public sealed class ApplicationMigrationPostgresTests
{
    [ApplicationMigrationPostgresFact]
    [Trait("Category", "ApplicationMigrationPostgres")]
    public async Task FreshMigration_IsIdempotentAndPreservesSessionAcrossConnections()
    {
        var adminBuilder = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("OPENCONNECT_TEST_APPLICATION_POSTGRES_ADMIN"))
        {
            Pooling = false
        };
        var databaseName = "oc_migration_test_" + Guid.NewGuid().ToString("N");
        var created = false;
        await using var admin = new NpgsqlConnection(adminBuilder.ConnectionString);
        await admin.OpenAsync();
        try
        {
            await using (var create = new NpgsqlCommand($"CREATE DATABASE \"{databaseName}\"", admin))
                await create.ExecuteNonQueryAsync();
            created = true;
            var databaseBuilder = new NpgsqlConnectionStringBuilder(adminBuilder.ConnectionString) { Database = databaseName };
            var options = new DbContextOptionsBuilder<OpenConnectDbContext>()
                .UseNpgsql(databaseBuilder.ConnectionString,
                    npgsql => npgsql.MigrationsAssembly(typeof(ProductionHostRegistration).Assembly.FullName))
                .Options;
            var sessionId = Guid.NewGuid();
            await using (var db = new OpenConnectDbContext(options))
            {
                await db.GetService<IMigrator>().MigrateAsync("20261128131852_InitialApplication");
                await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO openconnect.\"Sessions\" (\"SessionId\", \"TenantScope\", \"PrincipalScope\", \"Version\", \"CreatedUtc\", \"UpdatedUtc\") VALUES ({sessionId}, {"tenant"}, {"principal"}, {1L}, {DateTime.UtcNow}, {DateTime.UtcNow})");
                await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO openconnect.\"Events\" (\"EventId\", \"TenantScope\", \"SessionId\", \"Sequence\", \"EventType\", \"SanitizedPayload\", \"OccurredUtc\") VALUES ({Guid.NewGuid()}, {"tenant"}, {sessionId}, {1L}, {"legacy"}, {"safe"}, {DateTime.UtcNow})");
                await db.Database.ExecuteSqlRawAsync("""
                    INSERT INTO openconnect."MessagingConversations" ("TenantId", "ApplicationId", "ConversationId", "SecurityProfile", "State", "MembershipVersion", "CryptoEpoch", "NextSequence", "CreatedAtUtc")
                    VALUES ('tenant', 'app', 'conversation', 'PrivateE2EE', 'Active', 1, 1, 1, now());
                    INSERT INTO openconnect."MessagingAttachments" ("TenantId", "ApplicationId", "AttachmentId", "ConversationId", "ObjectKey", "ObjectVersion", "EncryptedSizeBytes", "EncryptedDigestSha256", "State", "CreatedAtUtc", "ExpiresAtUtc")
                    VALUES ('tenant', 'app', 'attachment', 'conversation', 'object', 'version', 5, 'digest', 'Committed', now(), now() + interval '1 day');
                    """);
                await db.Database.MigrateAsync();
            }
            await using (var db = new OpenConnectDbContext(options))
            {
                await db.Database.MigrateAsync();
                Assert.Equal(7, (await db.Database.GetAppliedMigrationsAsync()).Count());
                await using var connection = new NpgsqlConnection(databaseBuilder.ConnectionString);
                await connection.OpenAsync();
                await using var query = new NpgsqlCommand("SELECT \"TenantScope\" FROM openconnect.\"Sessions\" WHERE \"SessionId\" = @id", connection);
                query.Parameters.AddWithValue("id", sessionId);
                Assert.Equal("tenant", await query.ExecuteScalarAsync());
                await using var eventQuery = new NpgsqlCommand("SELECT \"SanitizedPayload\", \"TaskId\" FROM openconnect.\"Events\" WHERE \"SessionId\" = @id", connection);
                eventQuery.Parameters.AddWithValue("id", sessionId);
                await using var reader = await eventQuery.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal("safe", reader.GetString(0));
                Assert.True(reader.IsDBNull(1));
                await reader.DisposeAsync();
                await using var attachmentQuery = new NpgsqlCommand("SELECT \"ObjectKey\", \"ObjectVersion\", \"ReservationPrincipalId\", \"ReservationDeviceId\" FROM openconnect.\"MessagingAttachments\" WHERE \"AttachmentId\" = 'attachment'", connection);
                await using var attachment = await attachmentQuery.ExecuteReaderAsync();
                Assert.True(await attachment.ReadAsync());
                Assert.Equal("object", attachment.GetString(0));
                Assert.Equal("version", attachment.GetString(1));
                Assert.True(attachment.IsDBNull(2));
                Assert.True(attachment.IsDBNull(3));
                await attachment.DisposeAsync();
                await using var sequenceQuery = new NpgsqlCommand("SELECT \"NextEventSequence\" FROM openconnect.\"MessagingConversations\" WHERE \"ConversationId\" = 'conversation'", connection);
                Assert.Equal(1L, await sequenceQuery.ExecuteScalarAsync());
                await using var coverageQuery = new NpgsqlCommand("SELECT \"ReplayJournalStartedAtCreation\" FROM openconnect.\"MessagingConversations\" WHERE \"ConversationId\" = 'conversation'", connection);
                Assert.Equal(false, await coverageQuery.ExecuteScalarAsync());
                await Assert.ThrowsAsync<NotSupportedException>(() => db.GetService<IMigrator>().MigrateAsync("20261128131852_InitialApplication"));
            }
        }
        finally
        {
            if (created)
            {
                await using var drop = new NpgsqlCommand($"DROP DATABASE \"{databaseName}\"", admin);
                await drop.ExecuteNonQueryAsync();
            }
        }
    }
}
