#if NET10_0_OR_GREATER
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Persistence.EFCore.Messaging;
using OpenConnect.Samples.Blazor;
using OpenConnect.Samples.Blazor.Messaging;

using Xunit;

namespace OpenConnect.Hosting.AspNetCore.Tests;

public sealed class SampleMessagingReplayStoreTests
{
    [Fact]
    public async Task Equal_sequences_replay_with_current_membership_and_application_isolation()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<BlazorDbContext>().UseSqlite(connection).Options;
        await using var db = new BlazorDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var ids = new[] { Ulid.NewUlid().ToString(), Ulid.NewUlid().ToString() };
        foreach (var id in ids)
        {
            var conversation = new MessagingConversationEntity
            {
                TenantId = tenant.Value.ToString(),
                ApplicationId = "app",
                ConversationId = id,
                SecurityProfile = "AgentE2EE",
                State = "Active",
                MembershipVersion = 1,
                CryptoEpoch = 1,
                NextSequence = 2,
                CreatedAtUtc = DateTime.UtcNow
            };
            conversation.Participants.Add(new MessagingParticipantEntity
            {
                Id = Guid.NewGuid(),
                TenantId = tenant.Value.ToString(),
                ApplicationId = "app",
                ConversationId = id,
                Kind = "Human",
                PrincipalId = principal.Value.ToString(),
                ParticipantKey = principal.Value.ToString(),
                Role = "Member",
                Status = "Active",
                JoinVersion = 1,
                JoinedAtUtc = DateTime.UtcNow
            });
            db.Add(conversation);
            db.Add(new MessagingMessageEntity
            {
                TenantId = tenant.Value.ToString(),
                ApplicationId = "app",
                ConversationId = id,
                MessageId = Ulid.NewUlid().ToString(),
                Sequence = 1,
                SenderKind = "Human",
                SenderPrincipalId = principal.Value.ToString(),
                SenderKey = principal.Value.ToString(),
                Protocol = "v1",
                CryptoEpoch = 1,
                CiphertextBase64 = "YQ==",
                NonceBase64 = "Yg==",
                AuthTagBase64 = "Yw==",
                ClientOperationId = Guid.NewGuid().ToString(),
                PayloadDigestSha256 = new string('a', 64),
                CreatedAtUtc = DateTime.UtcNow
            });
        }
        await db.SaveChangesAsync();
        var store = new TodoMessagingEventReplayStore(db);
        var positions = new Dictionary<string, long>();
        var first = (await store.ReplayAsync(tenant, "app", principal, null, positions, 1)).Single();
        positions.Add(first.ConversationId!.Value.Value.ToString(), first.Sequence);
        var second = (await store.ReplayAsync(tenant, "app", principal, null, positions, 1)).Single();
        Assert.NotEqual(first.ConversationId, second.ConversationId);
        Assert.Equal(1, second.Sequence);
        using var payload = JsonDocument.Parse(first.PayloadJson);
        Assert.Equal(first.ConversationId.Value.Value.ToString(), payload.RootElement.GetProperty("conversationId").GetString());
        var revoked = await db.Set<MessagingParticipantEntity>().SingleAsync(p => p.ConversationId == second.ConversationId!.Value.Value.ToString());
        revoked.Status = "Removed";
        await db.SaveChangesAsync();
        Assert.Empty(await store.ReplayAsync(tenant, "app", principal, null, positions, 1));
        Assert.Empty(await store.ReplayAsync(tenant, "other", principal, null, new Dictionary<string, long>(), 1));
        Assert.Empty(await store.ReplayAsync(tenant, "app", new PrincipalId(Ulid.NewUlid()), null, new Dictionary<string, long>(), 1));
        Assert.Empty(await store.ReplayAsync(new TenantId(Ulid.NewUlid()), "app", principal, null, new Dictionary<string, long>(), 1));
    }
}
#endif
