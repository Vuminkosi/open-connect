using Microsoft.EntityFrameworkCore;
using OpenConnect.Abstractions;
using OpenConnect.Metering;

namespace OpenConnect.Persistence.EFCore.Metering;

/// <summary>EF Core entity storing a content-free, tenant-scoped <see cref="ModelUsageEvent"/>.</summary>
public sealed class UsageLedgerEntity
{
    public string EventId { get; set; } = string.Empty;
    public string TenantId { get; set; } = string.Empty;
    public string AttemptId { get; set; } = string.Empty;
    public string Provider { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public decimal? InputTokens { get; set; }
    public decimal? OutputTokens { get; set; }
    public decimal? CacheReadTokens { get; set; }
    public decimal? CacheWriteTokens { get; set; }
    public decimal? Cost { get; set; }
    public CostState CostState { get; set; }
    public UsageProvenance Provenance { get; set; }
    public DateTimeOffset RecordedAtUtc { get; set; }
}

/// <summary>EF Core entity storing tenant-scoped budget limits, spend, and open reservations.</summary>
public sealed class BudgetAccountEntity
{
    public string TenantId { get; set; } = string.Empty;
    public string ScopeKey { get; set; } = string.Empty;
    public decimal Limit { get; set; }
    public decimal Spent { get; set; }
    public decimal Reserved { get; set; }
    public bool IsBlocked { get; set; }
}

/// <summary>EF Core entity storing an open budget reservation for transactional settle/release.</summary>
public sealed class BudgetReservationEntity
{
    public Guid ReservationId { get; set; }
    public string TenantId { get; set; } = string.Empty;
    public string ScopeKey { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
}

/// <summary>ModelBuilder extension registering OpenConnect metering tables.</summary>
public static class OpenConnectMeteringModelBuilderExtensions
{
    public static ModelBuilder ApplyOpenConnectMeteringModel(this ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.Entity<UsageLedgerEntity>(entity =>
        {
            entity.ToTable("UsageLedger", "openconnect");
            entity.HasKey(x => x.EventId);
            entity.Property(x => x.EventId).HasMaxLength(64);
            entity.Property(x => x.TenantId).HasMaxLength(64);
            entity.Property(x => x.AttemptId).HasMaxLength(64);
            entity.Property(x => x.Provider).HasMaxLength(128);
            entity.Property(x => x.Model).HasMaxLength(256);
            entity.HasIndex(x => x.TenantId);
        });

        modelBuilder.Entity<BudgetAccountEntity>(entity =>
        {
            entity.ToTable("BudgetAccounts", "openconnect");
            entity.HasKey(x => new { x.TenantId, x.ScopeKey });
            entity.Property(x => x.TenantId).HasMaxLength(64);
            entity.Property(x => x.ScopeKey).HasMaxLength(256);
        });

        modelBuilder.Entity<BudgetReservationEntity>(entity =>
        {
            entity.ToTable("BudgetReservations", "openconnect");
            entity.HasKey(x => x.ReservationId);
            entity.Property(x => x.TenantId).HasMaxLength(64);
            entity.Property(x => x.ScopeKey).HasMaxLength(256);
            entity.HasIndex(x => new { x.TenantId, x.ScopeKey });
        });

        return modelBuilder;
    }
}

/// <summary>EF Core-backed idempotent, tenant-scoped <see cref="IUsageLedger"/>.</summary>
public sealed class EfUsageLedger : IUsageLedger
{
    private readonly DbContext _db;

    public EfUsageLedger(DbContext db)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
    }

    public async ValueTask<bool> AppendAsync(ModelUsageEvent usage, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(usage);
        usage.Validate();
        if (usage.TenantId is null || usage.TenantId.Value.Value == default)
            throw new ArgumentException("TenantId is required for durable usage ledger entries.", nameof(usage));

        var eventId = usage.EventId.ToString();
        var tenantId = usage.TenantId.Value.Value.ToString();
        var existing = await _db.Set<UsageLedgerEntity>()
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.EventId == eventId, cancellationToken)
            .ConfigureAwait(false);

        if (existing is not null)
        {
            if (Matches(existing, usage, tenantId))
                return false;
            throw new InvalidOperationException("An event with this identifier already exists with different content.");
        }

        _db.Set<UsageLedgerEntity>().Add(new UsageLedgerEntity
        {
            EventId = eventId,
            TenantId = tenantId,
            AttemptId = usage.AttemptId.ToString(),
            Provider = usage.Provider,
            Model = usage.Model,
            InputTokens = usage.Usage.Quantity.Input,
            OutputTokens = usage.Usage.Quantity.Output,
            CacheReadTokens = usage.Usage.Quantity.CacheRead,
            CacheWriteTokens = usage.Usage.Quantity.CacheWrite,
            Cost = usage.Cost,
            CostState = usage.CostState,
            Provenance = usage.Provenance,
            RecordedAtUtc = DateTimeOffset.UtcNow
        });

        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>Returns all usage events belonging exclusively to the specified tenant.</summary>
    public async Task<IReadOnlyList<ModelUsageEvent>> ListByTenantAsync(
        TenantId tenantId,
        CancellationToken cancellationToken = default)
    {
        if (tenantId.Value == default)
            throw new ArgumentException("TenantId must not be empty.", nameof(tenantId));

        var tenantKey = tenantId.Value.ToString();
        var rows = await _db.Set<UsageLedgerEntity>()
            .AsNoTracking()
            .Where(x => x.TenantId == tenantKey)
            .OrderBy(x => x.EventId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return rows.Select(ToModel).ToArray();
    }

    private static bool Matches(UsageLedgerEntity row, ModelUsageEvent usage, string tenantId) =>
        string.Equals(row.TenantId, tenantId, StringComparison.Ordinal) &&
        string.Equals(row.AttemptId, usage.AttemptId.ToString(), StringComparison.Ordinal) &&
        string.Equals(row.Provider, usage.Provider, StringComparison.Ordinal) &&
        string.Equals(row.Model, usage.Model, StringComparison.Ordinal) &&
        row.InputTokens == usage.Usage.Quantity.Input &&
        row.OutputTokens == usage.Usage.Quantity.Output &&
        row.CacheReadTokens == usage.Usage.Quantity.CacheRead &&
        row.CacheWriteTokens == usage.Usage.Quantity.CacheWrite &&
        row.Cost == usage.Cost &&
        row.CostState == usage.CostState &&
        row.Provenance == usage.Provenance;

    private static ModelUsageEvent ToModel(UsageLedgerEntity row) =>
        new(
            Ulid.Parse(row.EventId),
            Ulid.Parse(row.AttemptId),
            row.Provider,
            row.Model,
            new NormalizedUsage(new UsageQuantity(row.InputTokens, row.OutputTokens, row.CacheReadTokens, row.CacheWriteTokens)),
            row.Cost,
            row.CostState,
            row.Provenance)
        {
            TenantId = new TenantId(Ulid.Parse(row.TenantId))
        };
}

/// <summary>EF Core-backed, tenant-scoped transactional <see cref="IBudgetGuard"/>.</summary>
public sealed class EfBudgetGuard : IBudgetGuard
{
    private readonly DbContext _db;
    private readonly TenantId _tenantId;
    private readonly MissingCostPolicy _missingCostPolicy;
    private readonly object _gate = new();

    public EfBudgetGuard(
        DbContext db,
        TenantId tenantId,
        MissingCostPolicy missingCostPolicy = MissingCostPolicy.TreatAsReserved)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        if (tenantId.Value == default)
            throw new ArgumentException("TenantId must not be empty.", nameof(tenantId));
        _tenantId = tenantId;
        _missingCostPolicy = missingCostPolicy;
    }

    public void ConfigureLimit(string scopeKey, decimal limit)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeKey);
        if (limit < 0)
            throw new ArgumentOutOfRangeException(nameof(limit), "Limits cannot be negative.");

        var tenantKey = _tenantId.Value.ToString();
        lock (_gate)
        {
            var account = _db.Set<BudgetAccountEntity>().Find(tenantKey, scopeKey);
            if (account is null)
            {
                _db.Set<BudgetAccountEntity>().Add(new BudgetAccountEntity
                {
                    TenantId = tenantKey,
                    ScopeKey = scopeKey,
                    Limit = limit
                });
            }
            else
            {
                account.Limit = limit;
            }
            _db.SaveChanges();
        }
    }

    public decimal Spent(string scopeKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeKey);
        var tenantKey = _tenantId.Value.ToString();
        lock (_gate)
        {
            var account = _db.Set<BudgetAccountEntity>().AsNoTracking()
                .FirstOrDefault(x => x.TenantId == tenantKey && x.ScopeKey == scopeKey);
            return account?.Spent ?? 0m;
        }
    }

    public BudgetReservation? TryReserve(string scopeKey, decimal estimatedAmount)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeKey);
        if (estimatedAmount < 0)
            throw new ArgumentOutOfRangeException(nameof(estimatedAmount));

        var tenantKey = _tenantId.Value.ToString();
        lock (_gate)
        {
            var account = _db.Set<BudgetAccountEntity>().Find(tenantKey, scopeKey);
            if (account is null || account.IsBlocked)
                return null;
            if (account.Spent + account.Reserved + estimatedAmount > account.Limit)
                return null;

            var reservationId = Guid.NewGuid();
            account.Reserved += estimatedAmount;
            _db.Set<BudgetReservationEntity>().Add(new BudgetReservationEntity
            {
                ReservationId = reservationId,
                TenantId = tenantKey,
                ScopeKey = scopeKey,
                Amount = estimatedAmount,
                CreatedAtUtc = DateTimeOffset.UtcNow
            });
            _db.SaveChanges();
            return new BudgetReservation(reservationId, scopeKey, estimatedAmount);
        }
    }

    public void Settle(BudgetReservation reservation, decimal? actualCost)
    {
        ArgumentNullException.ThrowIfNull(reservation);
        if (actualCost < 0)
            throw new ArgumentOutOfRangeException(nameof(actualCost));

        var tenantKey = _tenantId.Value.ToString();
        lock (_gate)
        {
            var stored = _db.Set<BudgetReservationEntity>()
                .FirstOrDefault(x => x.ReservationId == reservation.Id && x.TenantId == tenantKey);
            if (stored is null)
                return;

            var account = _db.Set<BudgetAccountEntity>().Find(tenantKey, stored.ScopeKey);
            if (account is not null)
            {
                account.Reserved = Math.Max(0m, account.Reserved - stored.Amount);
                if (actualCost is null && _missingCostPolicy == MissingCostPolicy.Deny)
                    account.IsBlocked = true;
                account.Spent += actualCost ?? stored.Amount;
            }

            _db.Set<BudgetReservationEntity>().Remove(stored);
            _db.SaveChanges();
        }
    }

    public void Release(BudgetReservation reservation)
    {
        ArgumentNullException.ThrowIfNull(reservation);
        var tenantKey = _tenantId.Value.ToString();
        lock (_gate)
        {
            var stored = _db.Set<BudgetReservationEntity>()
                .FirstOrDefault(x => x.ReservationId == reservation.Id && x.TenantId == tenantKey);
            if (stored is null)
                return;

            var account = _db.Set<BudgetAccountEntity>().Find(tenantKey, stored.ScopeKey);
            if (account is not null)
                account.Reserved = Math.Max(0m, account.Reserved - stored.Amount);

            _db.Set<BudgetReservationEntity>().Remove(stored);
            _db.SaveChanges();
        }
    }
}
