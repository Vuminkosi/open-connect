using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Persistence;
using OpenConnect.Persistence.EFCore.Context;
using OpenConnect.Persistence.EFCore.Entities;
using OpenConnect.Persistence.EFCore.Stores;
using Xunit;

namespace OpenConnect.Persistence.EFCore.Tests;

public sealed class EfPersistenceDefectRegressionTests
{
    private static readonly TenantId TenantA = new(Ulid.NewUlid());
    private static readonly TenantId TenantB = new(Ulid.NewUlid());
    private static readonly PrincipalId Principal1 = new(Ulid.NewUlid());
    private static readonly PrincipalId Principal2 = new(Ulid.NewUlid());

    // -------------------------------------------------------------------------
    // Issue #224: EfOutboxStore.EnqueueAsync stamps TenantScope and EventId
    // -------------------------------------------------------------------------

    [Fact]
    public async Task EfOutboxStore_EnqueueAsync_stamps_tenant_scope_and_enforces_tenant_event_uniqueness()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateContext(connection);
        await db.Database.EnsureCreatedAsync();

        var store = new EfOutboxStore<RelationalPersistenceTests.ApplicationDbContext>(db);
        var entryA = new OutboxEntry(Guid.NewGuid(), "events.order.created", "{\"order\":1}")
        {
            TenantId = TenantA,
            EventId = "order-created-42"
        };
        var entryB = new OutboxEntry(Guid.NewGuid(), "events.order.created", "{\"order\":1}")
        {
            TenantId = TenantB,
            EventId = "order-created-42"
        };

        await store.EnqueueAsync(entryA);
        await store.EnqueueAsync(entryB);

        var rowA = await db.Set<OutboxEntity>().AsNoTracking().SingleAsync(x => x.Id == entryA.Id);
        var rowB = await db.Set<OutboxEntity>().AsNoTracking().SingleAsync(x => x.Id == entryB.Id);
        Assert.Equal(TenantA.Value.ToString(), rowA.TenantScope);
        Assert.Equal("order-created-42", rowA.EventId);
        Assert.Equal(TenantB.Value.ToString(), rowB.TenantScope);
        Assert.Equal("order-created-42", rowB.EventId);

        var pending = await store.GetPendingAsync(10);
        Assert.Contains(pending, x => x.Id == entryA.Id && x.TenantId == TenantA && x.EventId == "order-created-42");
        Assert.Contains(pending, x => x.Id == entryB.Id && x.TenantId == TenantB && x.EventId == "order-created-42");

        // Duplicate (TenantScope, EventId) for the same tenant violates the unique index.
        await using var db2 = CreateContext(connection);
        var store2 = new EfOutboxStore<RelationalPersistenceTests.ApplicationDbContext>(db2);
        var duplicateSameTenant = new OutboxEntry(Guid.NewGuid(), "events.order.created", "{\"order\":1}")
        {
            TenantId = TenantA,
            EventId = "order-created-42"
        };
        await Assert.ThrowsAsync<DbUpdateException>(() => store2.EnqueueAsync(duplicateSameTenant));
    }

    // -------------------------------------------------------------------------
    // Issue #102: EfSessionStore.UpsertAsync race handling and monotonic version
    // -------------------------------------------------------------------------

    [Fact]
    public async Task EfSessionStore_UpsertAsync_rejects_version_regression_cross_scope_reuse_and_update_race()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using (var setup = CreateContext(connection))
        {
            await setup.Database.EnsureCreatedAsync();
        }

        var sessionId = new SessionId(Ulid.NewUlid());

        // 1. Version regression is rejected with Conflict and stored version stays 5.
        await using (var db = CreateContext(connection))
        {
            var store = new EfSessionStore<RelationalPersistenceTests.ApplicationDbContext>(db);
            var created = await store.UpsertAsync(new SessionRecord(sessionId, TenantA, Principal1, 5));
            Assert.Equal(5, created.Version);
            Assert.NotNull(created.CreatedAt);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => store.UpsertAsync(new SessionRecord(sessionId, TenantA, Principal1, 1)));
            Assert.Contains(ErrorCodes.Conflict, ex.Message, StringComparison.Ordinal);

            var persisted = await store.GetAsync(sessionId, TenantA, Principal1);
            Assert.NotNull(persisted);
            Assert.Equal(5, persisted.Version);
        }

        // 2. Cross-tenant / cross-principal ID reuse fails with Conflict (not raw DbUpdateException) and never modifies TenantA's row.
        await using (var dbCross = CreateContext(connection))
        {
            var storeCross = new EfSessionStore<RelationalPersistenceTests.ApplicationDbContext>(dbCross);
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => storeCross.UpsertAsync(new SessionRecord(sessionId, TenantB, Principal2, 1)));
            Assert.Contains(ErrorCodes.Conflict, ex.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(dbCross.ChangeTracker.Entries<SessionEntity>(), e => e.State == EntityState.Added);

            Assert.Null(await storeCross.GetAsync(sessionId, TenantB, Principal2));
            var original = await storeCross.GetAsync(sessionId, TenantA, Principal1);
            Assert.NotNull(original);
            Assert.Equal(5, original.Version);
        }

        // 3. Concurrent update race throws EfConcurrencyConflict (not raw DbUpdateConcurrencyException).
        var racerRan = false;
        var updateRaceInterceptor = new BeforeSaveInterceptor(async ct =>
        {
            if (racerRan)
                return;
            racerRan = true;
            await using var racerDb = CreateContext(connection);
            var racerStore = new EfSessionStore<RelationalPersistenceTests.ApplicationDbContext>(racerDb);
            await racerStore.UpsertAsync(new SessionRecord(sessionId, TenantA, Principal1, 6), ct);
        });

        await using (var dbSlow = CreateContext(connection, updateRaceInterceptor))
        {
            var storeSlow = new EfSessionStore<RelationalPersistenceTests.ApplicationDbContext>(dbSlow);
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => storeSlow.UpsertAsync(new SessionRecord(sessionId, TenantA, Principal1, 7)));
            Assert.Contains(ErrorCodes.EfConcurrencyConflict, ex.Message, StringComparison.Ordinal);
            Assert.Empty(dbSlow.ChangeTracker.Entries<SessionEntity>());
        }

        // 4. Concurrent create race throws Conflict (not raw DbUpdateException).
        var racedSessionId = new SessionId(Ulid.NewUlid());
        var createRacerRan = false;
        var createRaceInterceptor = new BeforeSaveInterceptor(async ct =>
        {
            if (createRacerRan)
                return;
            createRacerRan = true;
            await using var racerDb = CreateContext(connection);
            var racerStore = new EfSessionStore<RelationalPersistenceTests.ApplicationDbContext>(racerDb);
            await racerStore.UpsertAsync(new SessionRecord(racedSessionId, TenantA, Principal1, 1), ct);
        });

        await using (var dbCreateSlow = CreateContext(connection, createRaceInterceptor))
        {
            var storeCreateSlow = new EfSessionStore<RelationalPersistenceTests.ApplicationDbContext>(dbCreateSlow);
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => storeCreateSlow.UpsertAsync(new SessionRecord(racedSessionId, TenantA, Principal1, 1)));
            Assert.Contains(ErrorCodes.Conflict, ex.Message, StringComparison.Ordinal);
            Assert.Empty(dbCreateSlow.ChangeTracker.Entries<SessionEntity>());
        }
    }

    // -------------------------------------------------------------------------
    // Issue #101: EfLeaseStore.TryAcquireAsync first-acquire race & non-unique DB error
    // -------------------------------------------------------------------------

    [Fact]
    public async Task EfLeaseStore_TryAcquireAsync_handles_first_acquire_race_and_propagates_non_unique_errors()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using (var setup = CreateContext(connection))
        {
            await setup.Database.EnsureCreatedAsync();
        }

        const string resourceKey = "outbox-supervisor";
        var racerInserted = false;
        var firstAcquireRaceInterceptor = new BeforeSaveInterceptor(async ct =>
        {
            if (racerInserted)
                return;
            racerInserted = true;
            await using var racerDb = CreateContext(connection);
            var racerStore = new EfLeaseStore<RelationalPersistenceTests.ApplicationDbContext>(racerDb);
            var won = await racerStore.TryAcquireAsync(
                new LeaseRecord(resourceKey, TenantA, "replica-winner", DateTimeOffset.UtcNow.AddMinutes(2), 1), ct);
            Assert.True(won);
        });

        // Losing first-acquire race returns false (no ArgumentNullException) and leaves no tracked Added entity.
        await using (var dbLoser = CreateContext(connection, firstAcquireRaceInterceptor))
        {
            var loserStore = new EfLeaseStore<RelationalPersistenceTests.ApplicationDbContext>(dbLoser);
            var acquired = await loserStore.TryAcquireAsync(
                new LeaseRecord(resourceKey, TenantA, "replica-loser", DateTimeOffset.UtcNow.AddMinutes(2), 1));
            Assert.False(acquired);
            Assert.DoesNotContain(dbLoser.ChangeTracker.Entries<LeaseEntity>(), e => e.State == EntityState.Added);

            var current = await loserStore.GetAsync(resourceKey, TenantA);
            Assert.NotNull(current);
            Assert.Equal("replica-winner", current.Owner);
        }

        // Non-unique DbUpdateException (simulated connection failure) propagates rather than returning false.
        var nonUniqueFailureInterceptor = new BeforeSaveInterceptor(_ =>
            throw new DbUpdateException("Simulated transient connection failure."));
        await using (var dbError = CreateContext(connection, nonUniqueFailureInterceptor))
        {
            var errorStore = new EfLeaseStore<RelationalPersistenceTests.ApplicationDbContext>(dbError);
            await Assert.ThrowsAsync<DbUpdateException>(() => errorStore.TryAcquireAsync(
                new LeaseRecord("other-resource", TenantA, "replica-1", DateTimeOffset.UtcNow.AddMinutes(2), 1)));
        }
    }

    // -------------------------------------------------------------------------
    // Issue #83: EfApprovalStore write-once, validation, binding digest, concurrency
    // -------------------------------------------------------------------------

    [Fact]
    public async Task EfApprovalStore_enforces_write_once_validation_binding_digest_and_concurrency()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using (var setup = CreateContext(connection))
        {
            await setup.Database.EnsureCreatedAsync();
        }

        var taskId = new TaskId(Ulid.NewUlid());
        var approvalId = Guid.NewGuid();
        var bindingHash = new string('a', 64);

        await using (var db = CreateContext(connection))
        {
            var store = new EfApprovalStore<RelationalPersistenceTests.ApplicationDbContext>(db);
            await store.CreateAsync(new ApprovalRecord(approvalId, TenantA, Principal1, taskId, "pending", null)
            {
                BoundArgumentsHash = bindingHash
            });

            var loaded = await store.GetAsync(approvalId, TenantA, Principal1);
            Assert.NotNull(loaded);
            Assert.Equal(bindingHash, loaded.BoundArgumentsHash);

            // Invalid decision values are rejected.
            await Assert.ThrowsAsync<ArgumentException>(() => store.DecideAsync(approvalId, TenantA, Principal1, ""));
            await Assert.ThrowsAsync<ArgumentException>(() => store.DecideAsync(approvalId, TenantA, Principal1, "maybe"));
            await Assert.ThrowsAsync<ArgumentException>(() => store.DecideAsync(approvalId, TenantA, Principal1, "APPROVED"));

            // First valid decision succeeds.
            await store.DecideAsync(approvalId, TenantA, Principal1, "approved");

            // Second decision is rejected with Conflict and leaves the original decision unchanged.
            var conflict = await Assert.ThrowsAsync<InvalidOperationException>(
                () => store.DecideAsync(approvalId, TenantA, Principal1, "denied"));
            Assert.Contains(ErrorCodes.Conflict, conflict.Message, StringComparison.Ordinal);

            var afterConflict = await store.GetAsync(approvalId, TenantA, Principal1);
            Assert.NotNull(afterConflict);
            Assert.Equal("decided", afterConflict.State);
            Assert.Equal("approved", afterConflict.Decision);
        }

        // Concurrent decide: two callers race on the same pending approval; exactly one succeeds.
        var concurrentApprovalId = Guid.NewGuid();
        await using (var seed = CreateContext(connection))
        {
            var seedStore = new EfApprovalStore<RelationalPersistenceTests.ApplicationDbContext>(seed);
            await seedStore.CreateAsync(new ApprovalRecord(concurrentApprovalId, TenantA, Principal1, taskId, "pending", null));
        }

        var decisions = new[] { "approved", "denied" };
        var results = await Task.WhenAll(decisions.Select(async decision =>
        {
            await using var ctx = CreateContext(connection);
            var store = new EfApprovalStore<RelationalPersistenceTests.ApplicationDbContext>(ctx);
            try
            {
                await store.DecideAsync(concurrentApprovalId, TenantA, Principal1, decision);
                return (Succeeded: true, Decision: decision, Error: (Exception?)null);
            }
            catch (InvalidOperationException ex)
            {
                return (Succeeded: false, Decision: decision, Error: (Exception?)ex);
            }
        }));

        var winner = Assert.Single(results, r => r.Succeeded);
        var loser = Assert.Single(results, r => !r.Succeeded);
        Assert.NotNull(loser.Error);
        Assert.Contains(ErrorCodes.Conflict, loser.Error!.Message, StringComparison.Ordinal);

        await using (var verify = CreateContext(connection))
        {
            var verifyStore = new EfApprovalStore<RelationalPersistenceTests.ApplicationDbContext>(verify);
            var finalRecord = await verifyStore.GetAsync(concurrentApprovalId, TenantA, Principal1);
            Assert.NotNull(finalRecord);
            Assert.Equal("decided", finalRecord.State);
            Assert.Equal(winner.Decision, finalRecord.Decision);
        }
    }

    // -------------------------------------------------------------------------
    // Issue #81: EfTaskStore.AcceptAsync idempotency unique-index race handling
    // -------------------------------------------------------------------------

    [Fact]
    public async Task EfTaskStore_AcceptAsync_handles_idempotency_unique_index_races()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using (var setup = CreateContext(connection))
        {
            await setup.Database.EnsureCreatedAsync();
        }

        // 1. Concurrent accept with identical TaskId and IdempotencyKey returns existing TaskRecord idempotently.
        var taskId1 = new TaskId(Ulid.NewUlid());
        var acceptance1 = new TaskAcceptance(taskId1, TenantA, Principal1, "idem-race-same");
        var racer1Ran = false;
        var sameTaskRace = new BeforeSaveInterceptor(async ct =>
        {
            if (racer1Ran)
                return;
            racer1Ran = true;
            await using var racerDb = CreateContext(connection);
            var racerStore = new EfTaskStore<RelationalPersistenceTests.ApplicationDbContext>(racerDb);
            await racerStore.AcceptAsync(acceptance1, ct);
        });

        await using (var db1 = CreateContext(connection, sameTaskRace))
        {
            var store1 = new EfTaskStore<RelationalPersistenceTests.ApplicationDbContext>(db1);
            var result = await store1.AcceptAsync(acceptance1);
            Assert.Equal(taskId1, result.Id);
            Assert.Equal(AgentRunState.Accepted, result.State);
            Assert.DoesNotContain(db1.ChangeTracker.Entries<TaskEntity>(), e => e.State == EntityState.Added);
        }

        // 2. Concurrent accept with same IdempotencyKey and DIFFERENT TaskId throws Conflict (not raw DbUpdateException).
        var winningTaskId = new TaskId(Ulid.NewUlid());
        var losingTaskId = new TaskId(Ulid.NewUlid());
        var racer2Ran = false;
        var conflictRace = new BeforeSaveInterceptor(async ct =>
        {
            if (racer2Ran)
                return;
            racer2Ran = true;
            await using var racerDb = CreateContext(connection);
            var racerStore = new EfTaskStore<RelationalPersistenceTests.ApplicationDbContext>(racerDb);
            await racerStore.AcceptAsync(new TaskAcceptance(winningTaskId, TenantA, Principal1, "idem-race-conflict"), ct);
        });

        await using (var db2 = CreateContext(connection, conflictRace))
        {
            var store2 = new EfTaskStore<RelationalPersistenceTests.ApplicationDbContext>(db2);
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => store2.AcceptAsync(new TaskAcceptance(losingTaskId, TenantA, Principal1, "idem-race-conflict")));
            Assert.Contains(ErrorCodes.Conflict, ex.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(db2.ChangeTracker.Entries<TaskEntity>(), e => e.State == EntityState.Added);
        }

        // 3. Unique violation inside an ambient transaction throws EfConcurrencyConflict and detaches the entity.
        var ambientTaskId = new TaskId(Ulid.NewUlid());
        var racer3Ran = false;
        var ambientRace = new BeforeSaveInterceptor(async ct =>
        {
            if (racer3Ran)
                return;
            racer3Ran = true;
            await using var racerDb = CreateContext(connection);
            var racerStore = new EfTaskStore<RelationalPersistenceTests.ApplicationDbContext>(racerDb);
            await racerStore.AcceptAsync(new TaskAcceptance(ambientTaskId, TenantA, Principal1, "idem-race-ambient"), ct);
        });

        await using (var db3 = CreateContext(connection, ambientRace))
        {
            await using var tx = await db3.Database.BeginTransactionAsync();
            var store3 = new EfTaskStore<RelationalPersistenceTests.ApplicationDbContext>(db3);
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => store3.AcceptAsync(new TaskAcceptance(ambientTaskId, TenantA, Principal1, "idem-race-ambient")));
            Assert.Contains(ErrorCodes.EfConcurrencyConflict, ex.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(db3.ChangeTracker.Entries<TaskEntity>(), e => e.State == EntityState.Added);
            await tx.RollbackAsync();
        }
    }

    private static RelationalPersistenceTests.ApplicationDbContext CreateContext(
        DbConnection connection,
        params IInterceptor[] interceptors)
    {
        var builder = new DbContextOptionsBuilder<RelationalPersistenceTests.ApplicationDbContext>()
            .UseSqlite(connection)
            .ReplaceService<IModelCacheKeyFactory, OpenConnectModelCacheKeyFactory>();
        if (interceptors.Length > 0)
            builder.AddInterceptors(interceptors);
        return new RelationalPersistenceTests.ApplicationDbContext(builder.Options, true);
    }

    private sealed class BeforeSaveInterceptor(Func<CancellationToken, Task> onSaving) : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            await onSaving(cancellationToken);
            return result;
        }
    }
}
