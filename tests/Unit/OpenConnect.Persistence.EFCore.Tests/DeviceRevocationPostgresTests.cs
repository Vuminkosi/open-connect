using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Persistence.EFCore.Context;
using OpenConnect.Persistence.EFCore.Messaging;
using Xunit;

namespace OpenConnect.Persistence.EFCore.Tests;

public sealed class DeviceRevocationPostgresFactAttribute : FactAttribute
{
    public DeviceRevocationPostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OPENCONNECT_TEST_DEVICE_POSTGRES")))
            Skip = "Set OPENCONNECT_TEST_DEVICE_POSTGRES to a disposable PostgreSQL database.";
    }
}

public sealed class DeviceRevocationPostgresTests
{
    [DeviceRevocationPostgresFact]
    public async Task AtomicRevocationRollsBackDeviceAndGrantWhenPushUpdateFails()
    {
        var connection = Environment.GetEnvironmentVariable("OPENCONNECT_TEST_DEVICE_POSTGRES");
        var options = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection).Options;
        var now = DateTimeOffset.UtcNow;
        var device = new DeviceRecord(new TenantId(Ulid.NewUlid()), "app", new PrincipalId(Ulid.NewUlid()),
            new DeviceId(Ulid.NewUlid()), DevicePlatform.Other, "device", "public-key", "fingerprint", DeviceStatus.Verified, now, now);
        var grant = new RefreshGrantRecord(device.TenantId, device.ApplicationId, new RefreshGrantId(Ulid.NewUlid()),
            "family", device.DeviceId, device.PrincipalId, "issuer", "subject", "audience", Guid.NewGuid().ToString("N"),
            RefreshGrantStatus.Active, now, now.AddHours(1));
        await using (var setup = new OpenConnectDbContext(options))
        {
            await setup.Database.EnsureCreatedAsync();
            var store = new EfDeviceEnrollmentStore<OpenConnectDbContext>(setup);
            await store.UpsertDeviceAsync(device);
            await store.CreateRefreshGrantAsync(grant);
            await store.UpsertPushRegistrationAsync(new PushRegistrationRecord(device.TenantId, device.ApplicationId,
                new PushRegistrationId(Ulid.NewUlid()), device.PrincipalId, device.DeviceId, PushProviderKind.Fcm,
                "protected-handle", true, PushRegistrationStatus.Active, now));
        }
        var failingOptions = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection).AddInterceptors(new FailPushUpdate()).Options;
        await using (var failing = new OpenConnectDbContext(failingOptions))
        {
            var store = (IAtomicDeviceRevocationStore)new EfDeviceEnrollmentStore<OpenConnectDbContext>(failing);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.RevokeDeviceAtomicallyAsync(device, now.AddSeconds(1)).AsTask());
        }
        // Even if a caller catches the failure and commits its outer transaction,
        // no partial revocation writes may escape the failed operation.
        await using (var failing = new OpenConnectDbContext(failingOptions))
        await using (var outer = await failing.Database.BeginTransactionAsync())
        {
            var store = (IAtomicDeviceRevocationStore)new EfDeviceEnrollmentStore<OpenConnectDbContext>(failing);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.RevokeDeviceAtomicallyAsync(device, now.AddSeconds(1)).AsTask());
            await outer.CommitAsync();
        }
        await using var verify = new OpenConnectDbContext(options);
        var verifyStore = new EfDeviceEnrollmentStore<OpenConnectDbContext>(verify);
        Assert.Equal(DeviceStatus.Verified, (await verifyStore.GetDeviceAsync(device.TenantId, device.DeviceId))!.Status);
        Assert.Equal(RefreshGrantStatus.Active, (await verifyStore.GetRefreshGrantByTokenHashAsync(grant.TokenHashSha256))!.Status);
        var push = await verify.MessagingPushRegistrations.AsNoTracking().SingleAsync(p => p.TenantId == device.TenantId.Value.ToString());
        Assert.Equal(nameof(PushRegistrationStatus.Active), push.Status);
        Assert.True(push.ConsentGranted);
        await using (var success = new OpenConnectDbContext(options))
        await using (var outer = await success.Database.BeginTransactionAsync())
        {
            var store = (IAtomicDeviceRevocationStore)new EfDeviceEnrollmentStore<OpenConnectDbContext>(success);
            await store.RevokeDeviceAtomicallyAsync(device, now.AddSeconds(1));
            await outer.CommitAsync();
        }
        await using var after = new OpenConnectDbContext(options);
        var afterStore = new EfDeviceEnrollmentStore<OpenConnectDbContext>(after);
        Assert.Equal(DeviceStatus.Revoked, (await afterStore.GetDeviceAsync(device.TenantId, device.DeviceId))!.Status);
        Assert.Equal(RefreshGrantStatus.Revoked, (await afterStore.GetRefreshGrantByTokenHashAsync(grant.TokenHashSha256))!.Status);
        var revokedPush = await after.MessagingPushRegistrations.AsNoTracking().SingleAsync(p => p.TenantId == device.TenantId.Value.ToString());
        Assert.Equal(nameof(PushRegistrationStatus.Revoked), revokedPush.Status);
        Assert.False(revokedPush.ConsentGranted);
    }

    [DeviceRevocationPostgresFact]
    public async Task ConcurrentNewFamilyCannotBindTwoDevices()
    {
        var connection = Environment.GetEnvironmentVariable("OPENCONNECT_TEST_DEVICE_POSTGRES");
        var options = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection).Options;
        var now = DateTimeOffset.UtcNow;
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        DeviceRecord Device() => new(tenant, "app", principal, new DeviceId(Ulid.NewUlid()),
            DevicePlatform.Other, "device", "public-key", "fingerprint", DeviceStatus.Verified, now, now);
        var first = Device();
        var second = Device();
        RefreshGrantRecord Grant(DeviceRecord device) => new(tenant, "app", new RefreshGrantId(Ulid.NewUlid()), "shared-family",
            device.DeviceId, principal, "issuer", "subject", "audience", Guid.NewGuid().ToString("N"), RefreshGrantStatus.Active, now, now.AddHours(1));
        var firstGrant = Grant(first);
        var secondGrant = Grant(second);
        await using (var setup = new OpenConnectDbContext(options))
        {
            await setup.Database.EnsureCreatedAsync();
            var store = new EfDeviceEnrollmentStore<OpenConnectDbContext>(setup);
            await store.UpsertDeviceAsync(first);
            await store.UpsertDeviceAsync(second);
        }
        var barrier = new FamilyLockBarrier();
        var gated = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection).AddInterceptors(barrier).Options;
        async Task<bool> CreateAsync(RefreshGrantRecord grant)
        {
            await using var db = new OpenConnectDbContext(gated);
            try
            { await new EfDeviceEnrollmentStore<OpenConnectDbContext>(db).CreateRefreshGrantAsync(grant); return true; }
            catch (MessagingDomainException exception) when (exception.ErrorCode == ErrorCodes.TokenReuseDetected) { return false; }
        }
        var results = await Task.WhenAll(CreateAsync(firstGrant), CreateAsync(secondGrant));
        Assert.Single(results, value => value);
        await using var verify = new OpenConnectDbContext(options);
        Assert.Equal(1, await verify.MessagingRefreshGrants.CountAsync(g => g.TenantId == tenant.Value.ToString() && g.FamilyId == "shared-family"));
    }

    [DeviceRevocationPostgresFact]
    public async Task FamilyRevocationBeforeSuccessorLockRejectsSuccessor()
    {
        var connection = Environment.GetEnvironmentVariable("OPENCONNECT_TEST_DEVICE_POSTGRES");
        var options = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection).Options;
        var now = DateTimeOffset.UtcNow;
        var device = new DeviceRecord(new TenantId(Ulid.NewUlid()), "app", new PrincipalId(Ulid.NewUlid()),
            new DeviceId(Ulid.NewUlid()), DevicePlatform.Other, "device", "public-key", "fingerprint", DeviceStatus.Verified, now, now);
        var first = new RefreshGrantRecord(device.TenantId, device.ApplicationId, new RefreshGrantId(Ulid.NewUlid()),
            "family", device.DeviceId, device.PrincipalId, "issuer", "subject", "audience", Guid.NewGuid().ToString("N"),
            RefreshGrantStatus.Rotated, now, now.AddHours(1));
        var next = first with { GrantId = new RefreshGrantId(Ulid.NewUlid()), TokenHashSha256 = Guid.NewGuid().ToString("N"), Status = RefreshGrantStatus.Active };
        await using (var setup = new OpenConnectDbContext(options))
        {
            await setup.Database.EnsureCreatedAsync();
            var store = new EfDeviceEnrollmentStore<OpenConnectDbContext>(setup);
            await store.UpsertDeviceAsync(device);
            await store.CreateRefreshGrantAsync(first);
        }
        var gate = new FamilyLockGate();
        var gatedOptions = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection).AddInterceptors(gate).Options;
        await using var nextContext = new OpenConnectDbContext(gatedOptions);
        var pending = new EfDeviceEnrollmentStore<OpenConnectDbContext>(nextContext).CreateRefreshGrantAsync(next).AsTask();
        try
        {
            await gate.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await using var revoking = new OpenConnectDbContext(options);
            await new EfDeviceEnrollmentStore<OpenConnectDbContext>(revoking).RevokeRefreshFamilyAsync(device.TenantId, first.FamilyId, now);
        }
        finally { gate.Resume.TrySetResult(); }
        var error = await Assert.ThrowsAsync<MessagingDomainException>(() => pending);
        Assert.Equal(ErrorCodes.TokenReuseDetected, error.ErrorCode);
        await using var verify = new OpenConnectDbContext(options);
        Assert.Null(await new EfDeviceEnrollmentStore<OpenConnectDbContext>(verify).GetRefreshGrantByTokenHashAsync(next.TokenHashSha256));
    }

    [DeviceRevocationPostgresFact]
    public async Task FamilyRevocationAfterSuccessorLockRevokesBothGrants()
    {
        var connection = Environment.GetEnvironmentVariable("OPENCONNECT_TEST_DEVICE_POSTGRES");
        var options = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection).Options;
        var now = DateTimeOffset.UtcNow;
        var device = new DeviceRecord(new TenantId(Ulid.NewUlid()), "app", new PrincipalId(Ulid.NewUlid()),
            new DeviceId(Ulid.NewUlid()), DevicePlatform.Other, "device", "public-key", "fingerprint", DeviceStatus.Verified, now, now);
        var first = new RefreshGrantRecord(device.TenantId, device.ApplicationId, new RefreshGrantId(Ulid.NewUlid()),
            "family", device.DeviceId, device.PrincipalId, "issuer", "subject", "audience", Guid.NewGuid().ToString("N"),
            RefreshGrantStatus.Rotated, now, now.AddHours(1));
        var next = first with { GrantId = new RefreshGrantId(Ulid.NewUlid()), TokenHashSha256 = Guid.NewGuid().ToString("N"), Status = RefreshGrantStatus.Active };
        await using (var setup = new OpenConnectDbContext(options))
        {
            await setup.Database.EnsureCreatedAsync();
            var store = new EfDeviceEnrollmentStore<OpenConnectDbContext>(setup);
            await store.UpsertDeviceAsync(device);
            await store.CreateRefreshGrantAsync(first);
        }
        var gate = new DeviceLockHeldGate();
        var gatedOptions = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection).AddInterceptors(gate).Options;
        await using var nextContext = new OpenConnectDbContext(gatedOptions);
        var pending = new EfDeviceEnrollmentStore<OpenConnectDbContext>(nextContext).CreateRefreshGrantAsync(next).AsTask();
        await gate.LockHeld.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var arrival = new DeviceWriteArrival();
        var revokeOptions = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection).AddInterceptors(arrival).Options;
        async Task RevokeAsync()
        {
            await using var db = new OpenConnectDbContext(revokeOptions);
            await new EfDeviceEnrollmentStore<OpenConnectDbContext>(db).RevokeRefreshFamilyAsync(device.TenantId, first.FamilyId, now);
        }
        var pendingRevoke = RevokeAsync();
        try
        { await arrival.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
        finally { gate.Resume.TrySetResult(); }
        await pending;
        await pendingRevoke;
        await using var verify = new OpenConnectDbContext(options);
        var stored = await new EfDeviceEnrollmentStore<OpenConnectDbContext>(verify).GetRefreshGrantByTokenHashAsync(next.TokenHashSha256);
        Assert.NotNull(stored);
        Assert.Equal(RefreshGrantStatus.Revoked, stored.Status);
    }

    [DeviceRevocationPostgresFact]
    public async Task RevocationAfterGrantLockRevokesTheCommittedGrant()
    {
        var connection = Environment.GetEnvironmentVariable("OPENCONNECT_TEST_DEVICE_POSTGRES");
        var options = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection).Options;
        var now = DateTimeOffset.UtcNow;
        var device = new DeviceRecord(new TenantId(Ulid.NewUlid()), "app", new PrincipalId(Ulid.NewUlid()),
            new DeviceId(Ulid.NewUlid()), DevicePlatform.Other, "device", "public-key", "fingerprint", DeviceStatus.Verified, now, now);
        var grant = new RefreshGrantRecord(device.TenantId, device.ApplicationId, new RefreshGrantId(Ulid.NewUlid()),
            "family", device.DeviceId, device.PrincipalId, "issuer", "subject", "audience", Guid.NewGuid().ToString("N"),
            RefreshGrantStatus.Active, now, now.AddHours(1));
        await using (var setup = new OpenConnectDbContext(options))
        {
            await setup.Database.EnsureCreatedAsync();
            await new EfDeviceEnrollmentStore<OpenConnectDbContext>(setup).UpsertDeviceAsync(device);
        }
        var lockGate = new DeviceLockHeldGate();
        var grantOptions = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection).AddInterceptors(lockGate).Options;
        await using var grantContext = new OpenConnectDbContext(grantOptions);
        var pendingGrant = new EfDeviceEnrollmentStore<OpenConnectDbContext>(grantContext).CreateRefreshGrantAsync(grant).AsTask();
        await lockGate.LockHeld.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var arrival = new DeviceWriteArrival();
        var revokeOptions = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection).AddInterceptors(arrival).Options;
        async Task RevokeAsync()
        {
            await using var db = new OpenConnectDbContext(revokeOptions);
            var store = new EfDeviceEnrollmentStore<OpenConnectDbContext>(db);
            await store.UpsertDeviceAsync(device with { Status = DeviceStatus.Revoked, RevokedAt = now.AddSeconds(1) });
            await store.RevokeAllDeviceRefreshGrantsAsync(device.TenantId, device.DeviceId, now.AddSeconds(1));
        }
        var pendingRevoke = RevokeAsync();
        try
        { await arrival.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
        finally { lockGate.Resume.TrySetResult(); }
        await pendingGrant;
        await pendingRevoke;
        await using var verify = new OpenConnectDbContext(options);
        var stored = await new EfDeviceEnrollmentStore<OpenConnectDbContext>(verify).GetRefreshGrantByTokenHashAsync(grant.TokenHashSha256);
        Assert.NotNull(stored);
        Assert.Equal(RefreshGrantStatus.Revoked, stored.Status);
    }

    [DeviceRevocationPostgresFact]
    public async Task RevocationBeforeGrantInsertPreventsActiveRefreshGrant()
    {
        var connection = Environment.GetEnvironmentVariable("OPENCONNECT_TEST_DEVICE_POSTGRES");
        var options = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection).Options;
        var now = DateTimeOffset.UtcNow;
        var device = new DeviceRecord(new TenantId(Ulid.NewUlid()), "app", new PrincipalId(Ulid.NewUlid()),
            new DeviceId(Ulid.NewUlid()), DevicePlatform.Other, "device", "public-key", "fingerprint", DeviceStatus.Verified, now, now);
        var grant = new RefreshGrantRecord(device.TenantId, device.ApplicationId, new RefreshGrantId(Ulid.NewUlid()),
            "family", device.DeviceId, device.PrincipalId, "issuer", "subject", "audience", Guid.NewGuid().ToString("N"),
            RefreshGrantStatus.Active, now, now.AddHours(1));
        await using (var setup = new OpenConnectDbContext(options))
        {
            await setup.Database.EnsureCreatedAsync();
            await new EfDeviceEnrollmentStore<OpenConnectDbContext>(setup).UpsertDeviceAsync(device);
        }

        var gate = new DeviceWriteGate();
        var gatedOptions = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection).AddInterceptors(gate).Options;
        await using var grantContext = new OpenConnectDbContext(gatedOptions);
        var pending = new EfDeviceEnrollmentStore<OpenConnectDbContext>(grantContext).CreateRefreshGrantAsync(grant).AsTask();
        try
        {
            await gate.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await using var revoking = new OpenConnectDbContext(options);
            await new EfDeviceEnrollmentStore<OpenConnectDbContext>(revoking)
                .UpsertDeviceAsync(device with { Status = DeviceStatus.Revoked, RevokedAt = now.AddSeconds(1) });
        }
        finally { gate.Resume.TrySetResult(); }
        var error = await Assert.ThrowsAsync<MessagingDomainException>(() => pending);
        Assert.Equal(ErrorCodes.DeviceRevoked, error.ErrorCode);
        await using var verify = new OpenConnectDbContext(options);
        Assert.Null(await new EfDeviceEnrollmentStore<OpenConnectDbContext>(verify).GetRefreshGrantByTokenHashAsync(grant.TokenHashSha256));
    }

    [DeviceRevocationPostgresFact]
    public async Task StaleDeviceUpdateCannotUndoConcurrentRevocation()
    {
        var connection = Environment.GetEnvironmentVariable("OPENCONNECT_TEST_DEVICE_POSTGRES");
        var options = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection).Options;
        var now = DateTimeOffset.UtcNow;
        var device = new DeviceRecord(new TenantId(Ulid.NewUlid()), "app", new PrincipalId(Ulid.NewUlid()),
            new DeviceId(Ulid.NewUlid()), DevicePlatform.Other, "device", "public-key", "fingerprint", DeviceStatus.Verified, now, now);
        await using (var setup = new OpenConnectDbContext(options))
        {
            await setup.Database.EnsureCreatedAsync();
            await new EfDeviceEnrollmentStore<OpenConnectDbContext>(setup).UpsertDeviceAsync(device);
        }

        var gate = new DeviceReadGate();
        var gatedOptions = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection).AddInterceptors(gate).Options;
        await using var staleContext = new OpenConnectDbContext(gatedOptions);
        var staleUpdate = new EfDeviceEnrollmentStore<OpenConnectDbContext>(staleContext)
            .UpsertDeviceAsync(device with { DisplayName = "stale update" }).AsTask();
        try
        {
            await gate.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await using var revoking = new OpenConnectDbContext(options);
            await new EfDeviceEnrollmentStore<OpenConnectDbContext>(revoking)
                .UpsertDeviceAsync(device with { Status = DeviceStatus.Revoked, RevokedAt = now.AddSeconds(1) });
        }
        finally { gate.Resume.TrySetResult(); }
        await Assert.ThrowsAsync<MessagingDomainException>(() => staleUpdate);
        await using var verify = new OpenConnectDbContext(options);
        var current = await new EfDeviceEnrollmentStore<OpenConnectDbContext>(verify).GetDeviceAsync(device.TenantId, device.DeviceId);
        Assert.NotNull(current);
        Assert.Equal(DeviceStatus.Revoked, current.Status);
        Assert.Equal("device", current.DisplayName);
    }

    private sealed class DeviceReadGate : DbCommandInterceptor
    {
        public TaskCompletionSource ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("MessagingDevices", StringComparison.Ordinal))
            {
                ReadStarted.TrySetResult();
                await Resume.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            }
            return result;
        }
    }

    private sealed class DeviceWriteGate : DbCommandInterceptor
    {
        public TaskCompletionSource WriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase) &&
                command.CommandText.Contains("MessagingDevices", StringComparison.Ordinal))
            {
                WriteStarted.TrySetResult();
                await Resume.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            }
            return result;
        }
    }

    private sealed class DeviceLockHeldGate : DbCommandInterceptor
    {
        public TaskCompletionSource LockHeld { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase) && command.CommandText.Contains("MessagingDevices", StringComparison.Ordinal))
            {
                LockHeld.TrySetResult();
                await Resume.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            }
            return result;
        }
    }

    private sealed class DeviceWriteArrival : DbCommandInterceptor
    {
        public TaskCompletionSource WriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("pg_advisory_xact_lock", StringComparison.Ordinal) ||
                (command.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase) && command.CommandText.Contains("MessagingDevices", StringComparison.Ordinal)))
                WriteStarted.TrySetResult();
            return ValueTask.FromResult(result);
        }
    }

    private sealed class FamilyLockGate : DbCommandInterceptor
    {
        public TaskCompletionSource WriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("pg_advisory_xact_lock", StringComparison.Ordinal))
            {
                WriteStarted.TrySetResult();
                await Resume.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            }
            return result;
        }
    }

    private sealed class FamilyLockBarrier : DbCommandInterceptor
    {
        private int _count;
        private readonly TaskCompletionSource _both = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("pg_advisory_xact_lock", StringComparison.Ordinal))
            {
                if (Interlocked.Increment(ref _count) == 2)
                    _both.TrySetResult();
                await _both.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            }
            return result;
        }
    }

    private sealed class FailPushUpdate : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase) && command.CommandText.Contains("MessagingPushRegistrations", StringComparison.Ordinal))
                throw new InvalidOperationException("synthetic push update failure");
            return ValueTask.FromResult(result);
        }
    }
}
