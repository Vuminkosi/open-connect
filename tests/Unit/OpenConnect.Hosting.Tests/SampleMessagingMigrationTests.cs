#if NET10_0_OR_GREATER
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using OpenConnect.Persistence.EFCore.Messaging;
using OpenConnect.Samples.Blazor;
using Xunit;

namespace OpenConnect.Hosting.AspNetCore.Tests;

public sealed class SampleMessagingMigrationTests
{
    [Fact]
    public async Task AttachmentReservationMigrationPreservesExistingAttachment()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<BlazorDbContext>()
            .UseSqlite(connection, sqlite => sqlite.MigrationsAssembly(typeof(BlazorDbContext).Assembly.FullName).MigrationsHistoryTable(BlazorDbContext.HistoryTable))
            .ConfigureWarnings(warnings => warnings.Ignore(RelationalEventId.PendingModelChangesWarning)).Options;
        await using var db = new BlazorDbContext(options);
        await db.GetService<IMigrator>().MigrateAsync("20261125164035_MessagingAndOperationalTasks");
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO oc_messagingconversations (TenantId, ApplicationId, ConversationId, SecurityProfile, State, MembershipVersion, CryptoEpoch, NextSequence, CreatedAtUtc)
            VALUES ('tenant', 'app', 'conversation', 'PrivateE2EE', 'Active', 1, 1, 1, '2026-01-01T00:00:00Z');
            INSERT INTO oc_messagingattachments (TenantId, ApplicationId, AttachmentId, ConversationId, ObjectKey, ObjectVersion, EncryptedSizeBytes, EncryptedDigestSha256, State, CreatedAtUtc, ExpiresAtUtc)
            VALUES ('tenant', 'app', 'attachment', 'conversation', 'object', 'version', 5, 'digest', 'Committed', '2026-01-01T00:00:00Z', '2027-01-01T00:00:00Z');
            """);
        await db.Database.MigrateAsync();
        await db.Database.MigrateAsync();
        Assert.False(db.Database.HasPendingModelChanges());
        var attachment = await db.Set<MessagingAttachmentEntity>().AsNoTracking().SingleAsync();
        Assert.Equal("object", attachment.ObjectKey);
        Assert.Equal("version", attachment.ObjectVersion);
        Assert.Null(attachment.ReservationPrincipalId);
        Assert.Null(attachment.ReservationDeviceId);
        var conversation = await db.Set<MessagingConversationEntity>().SingleAsync();
        Assert.Equal(1L, db.Entry(conversation).Property<long>("NextEventSequence").CurrentValue);
        Assert.False(db.Entry(conversation).Property<bool>("ReplayJournalStartedAtCreation").CurrentValue);
        await Assert.ThrowsAsync<NotSupportedException>(() => db.GetService<IMigrator>().MigrateAsync("20261125164035_MessagingAndOperationalTasks"));
    }
}
#endif
