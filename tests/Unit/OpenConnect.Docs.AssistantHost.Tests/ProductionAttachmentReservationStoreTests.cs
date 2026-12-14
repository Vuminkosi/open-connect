using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Docs.AssistantHost.Identity;
using OpenConnect.Hosting.AspNetCore.Messaging;
using OpenConnect.Persistence.EFCore.Context;
using OpenConnect.Persistence.EFCore.Messaging;
using OpenConnect.Privacy;
using Xunit;

namespace OpenConnect.Docs.AssistantHost.Tests;

public sealed class ProductionAttachmentReservationStoreTests
{
    [ApplicationMigrationPostgresFact]
    public async Task PostgresReservationObservesConcurrentDeviceRevocation()
    {
        var connection = Environment.GetEnvironmentVariable("OPENCONNECT_TEST_APPLICATION_POSTGRES_ADMIN")!;
        var options = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection,
            npgsql => npgsql.MigrationsAssembly(typeof(ProductionHostRegistration).Assembly.FullName)).Options;
        var cloud = Guid.NewGuid();
        var tenant = CloudTenantIdentity.ToHostTenantId(cloud);
        var app = Guid.NewGuid().ToString("D");
        var principal = new PrincipalId(Ulid.NewUlid());
        var device = new DeviceId(Ulid.NewUlid());
        var conversation = new ConversationId(Ulid.NewUlid());
        var now = DateTimeOffset.UtcNow;
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("tenant_id", tenant.Value.ToString()), new Claim("cloud_tenant_id", cloud.ToString("D")),
            new Claim("application_id", app), new Claim(ClaimTypes.NameIdentifier, principal.Value.ToString()),
            new Claim("device_id", device.Value.ToString()), new Claim("scope", "messaging.device")], ProductionAuthenticationHandler.SchemeName))
        };
        await using (var setup = new OpenConnectDbContext(options))
        {
            await setup.Database.MigrateAsync();
            await new EfDeviceEnrollmentStore<OpenConnectDbContext>(setup).UpsertDeviceAsync(new DeviceRecord(tenant, app, principal, device,
                DevicePlatform.Android, "phone", "key", "fingerprint", DeviceStatus.Verified, now, now));
            var member = new ConversationParticipant(conversation, ParticipantKind.Human, principal, null, ParticipantRole.Owner, ParticipantStatus.Active, 1, JoinedAt: now);
            await new EfMessagingConversationStore<OpenConnectDbContext>(setup).CreateConversationAsync(new ConversationRecord(tenant, app, conversation,
                ConversationSecurityProfile.PrivateE2EE, ConversationState.Active, 1, 1, 1, now, [member]));
        }
        await using var revocation = new OpenConnectDbContext(options);
        await using var transaction = await revocation.Database.BeginTransactionAsync();
        var tenantText = tenant.Value.ToString();
        var deviceText = device.Value.ToString();
        Assert.Equal(1, await revocation.MessagingDevices.Where(row => row.TenantId == tenantText && row.ApplicationId == app && row.DeviceId == deviceText)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, nameof(DeviceStatus.Revoked))));
        await using var writer = new OpenConnectDbContext(options);
        var initializer = new ProductionAttachmentInitializer(writer, new HttpContextAccessor { HttpContext = context }, TimeProvider.System);
        var pending = initializer.InitializeAsync(tenant, conversation, 3, new string('a', 64), TimeSpan.FromMinutes(15), default);
        try
        {
            await Task.Delay(300);
            Assert.False(pending.IsCompleted);
            await transaction.CommitAsync();
            await Assert.ThrowsAsync<MessagingDomainException>(() => pending.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.False(await writer.MessagingAttachments.AnyAsync(row => row.TenantId == tenantText && row.ApplicationId == app));
        }
        finally
        {
            await transaction.DisposeAsync();
            try
            { await pending.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (MessagingDomainException) { }
        }
    }

    [Fact]
    public async Task InitializationPersistsPreparedKeyAndRejectsRevokedDevice()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<OpenConnectDbContext>().UseSqlite(connection).Options;
        var cloud = Guid.NewGuid();
        var tenant = CloudTenantIdentity.ToHostTenantId(cloud);
        var app = Guid.NewGuid().ToString("D");
        var principal = new PrincipalId(Ulid.NewUlid());
        var device = new DeviceId(Ulid.NewUlid());
        var conversation = new ConversationId(Ulid.NewUlid());
        var now = DateTimeOffset.UtcNow;
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("tenant_id", tenant.Value.ToString()), new Claim("cloud_tenant_id", cloud.ToString("D")),
            new Claim("application_id", app), new Claim(ClaimTypes.NameIdentifier, principal.Value.ToString()),
            new Claim("device_id", device.Value.ToString()), new Claim("scope", "messaging.device")], ProductionAuthenticationHandler.SchemeName))
        };
        await using (var setup = new OpenConnectDbContext(options))
        {
            await setup.Database.EnsureCreatedAsync();
            await new EfDeviceEnrollmentStore<OpenConnectDbContext>(setup).UpsertDeviceAsync(new DeviceRecord(tenant, app, principal, device,
                DevicePlatform.Android, "phone", "key", "fingerprint", DeviceStatus.Verified, now, now));
            var member = new ConversationParticipant(conversation, ParticipantKind.Human, principal, null, ParticipantRole.Owner, ParticipantStatus.Active, 1, JoinedAt: now);
            await new EfMessagingConversationStore<OpenConnectDbContext>(setup).CreateConversationAsync(new ConversationRecord(tenant, app, conversation,
                ConversationSecurityProfile.PrivateE2EE, ConversationState.Active, 1, 1, 1, now, [member]));
        }
        AttachmentRecord record;
        await using (var db = new OpenConnectDbContext(options))
        {
            var initializer = new ProductionAttachmentInitializer(db, new HttpContextAccessor { HttpContext = context }, TimeProvider.System);
            record = await initializer.InitializeAsync(tenant, conversation, 3, new string('a', 64), TimeSpan.FromMinutes(15), default);
            await Assert.ThrowsAsync<MessagingDomainException>(() => initializer.InitializeAsync(tenant, conversation, 3, "bad", TimeSpan.FromMinutes(15), default));
        }
        await using (var verify = new OpenConnectDbContext(options))
        {
            var row = await verify.MessagingAttachments.SingleAsync();
            Assert.Equal(record.ObjectKey, row.ObjectKey);
            Assert.Equal("pending", row.ObjectVersion);
            Assert.Equal(principal.Value.ToString(), row.ReservationPrincipalId);
            Assert.Equal(device.Value.ToString(), row.ReservationDeviceId);
            row.State = nameof(AttachmentState.Committed);
            row.ObjectVersion = "version-1";
            await verify.SaveChangesAsync();
            var reservations = new ProductionAttachmentReservationStore(verify, new HttpContextAccessor { HttpContext = context }, TimeProvider.System);
            Assert.NotNull(await reservations.GetAsync(tenant, record.AttachmentId));
            await reservations.RemoveAsync(tenant, record.AttachmentId);
            Assert.NotNull(await reservations.GetAsync(tenant, record.AttachmentId));
            var storedDevice = await verify.MessagingDevices.SingleAsync();
            storedDevice.Status = nameof(DeviceStatus.Revoked);
            await verify.SaveChangesAsync();
        }
        await using (var db = new OpenConnectDbContext(options))
        {
            var initializer = new ProductionAttachmentInitializer(db, new HttpContextAccessor { HttpContext = context }, TimeProvider.System);
            await Assert.ThrowsAsync<MessagingDomainException>(() => initializer.InitializeAsync(tenant, conversation, 3, new string('a', 64), TimeSpan.FromMinutes(15), default));
            Assert.Equal(1, await db.MessagingAttachments.CountAsync());
        }
    }

    [Fact]
    public async Task ReservationSurvivesContextRecreationAndIsBoundToVerifiedOwner()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<OpenConnectDbContext>().UseSqlite(connection).Options;
        var cloud = Guid.NewGuid();
        var tenant = CloudTenantIdentity.ToHostTenantId(cloud);
        var app = Guid.NewGuid().ToString("D");
        var principal = new PrincipalId(Ulid.NewUlid());
        var device = new DeviceId(Ulid.NewUlid());
        var conversation = new ConversationId(Ulid.NewUlid());
        var attachment = new AttachmentId(Ulid.NewUlid());
        var now = DateTimeOffset.UtcNow;
        var expiry = now.AddMinutes(10);
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("tenant_id", tenant.Value.ToString()), new Claim("cloud_tenant_id", cloud.ToString("D")),
            new Claim("application_id", app), new Claim(ClaimTypes.NameIdentifier, principal.Value.ToString()),
            new Claim("device_id", device.Value.ToString()), new Claim("scope", "messaging.device")], ProductionAuthenticationHandler.SchemeName))
        };
        await using (var setup = new OpenConnectDbContext(options))
        {
            await setup.Database.EnsureCreatedAsync();
            await new EfDeviceEnrollmentStore<OpenConnectDbContext>(setup).UpsertDeviceAsync(new DeviceRecord(tenant, app, principal, device,
                DevicePlatform.Android, "phone", "key", "fingerprint", DeviceStatus.Verified, now, now));
            var member = new ConversationParticipant(conversation, ParticipantKind.Human, principal, null, ParticipantRole.Owner, ParticipantStatus.Active, 1, JoinedAt: now);
            await new EfMessagingConversationStore<OpenConnectDbContext>(setup).CreateConversationAsync(new ConversationRecord(tenant, app, conversation,
                ConversationSecurityProfile.PrivateE2EE, ConversationState.Active, 1, 1, 1, now, [member]));
            setup.MessagingAttachments.Add(new MessagingAttachmentEntity
            {
                TenantId = tenant.Value.ToString(),
                ApplicationId = app,
                AttachmentId = attachment.Value.ToString(),
                ConversationId = conversation.Value.ToString(),
                ObjectKey = "pending",
                ObjectVersion = "pending",
                EncryptedSizeBytes = 3,
                EncryptedDigestSha256 = "digest",
                State = nameof(AttachmentState.Reserved),
                CreatedAtUtc = now.UtcDateTime,
                ExpiresAtUtc = expiry.UtcDateTime
            });
            await setup.SaveChangesAsync();
            var store = new ProductionAttachmentReservationStore(setup, new HttpContextAccessor { HttpContext = context }, TimeProvider.System);
            await store.SaveAsync(new MessagingAttachmentReservation(tenant, app, attachment, conversation, principal, device, expiry));
        }
        await using var db = new OpenConnectDbContext(options);
        var reservations = new ProductionAttachmentReservationStore(db, new HttpContextAccessor { HttpContext = context }, TimeProvider.System);
        Assert.NotNull(await reservations.GetAsync(tenant, attachment));
        await reservations.SaveAsync(new MessagingAttachmentReservation(tenant, app, attachment, conversation, principal, device, expiry));
        var identity = (ClaimsIdentity)context.User.Identity!;
        var claim = identity.FindFirst("device_id")!;
        identity.RemoveClaim(claim);
        identity.AddClaim(new Claim("device_id", Ulid.NewUlid().ToString()));
        Assert.Null(await reservations.GetAsync(tenant, attachment));
        await Assert.ThrowsAsync<MessagingDomainException>(async () => await reservations.SaveAsync(new MessagingAttachmentReservation(tenant, app, attachment, conversation, principal, device, expiry)));
        identity.RemoveClaim(identity.FindFirst("device_id")!);
        identity.AddClaim(new Claim("device_id", device.Value.ToString()));
        await reservations.RemoveAsync(tenant, attachment);
        Assert.Null(await reservations.GetAsync(tenant, attachment));
    }
}
