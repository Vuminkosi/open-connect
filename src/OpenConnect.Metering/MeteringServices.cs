using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenConnect.Abstractions;

namespace OpenConnect.Metering;

/// <summary>Builds canonical tenant-scoped budget keys so tenants cannot spend or inspect each other's budgets.</summary>
public static class BudgetScope
{
    /// <summary>Returns a tenant-scoped budget key (for example <c>tenant:&lt;ulid&gt;</c> or <c>tenant:&lt;ulid&gt;:&lt;scope&gt;</c>).</summary>
    public static string ForTenant(TenantId tenantId, string? scope = null)
    {
        if (tenantId.Value == default)
            throw new ArgumentException("TenantId must not be empty.", nameof(tenantId));
        return string.IsNullOrWhiteSpace(scope)
            ? $"tenant:{tenantId.Value}"
            : $"tenant:{tenantId.Value}:{scope.Trim()}";
    }
}

/// <summary>Typed, machine-readable denial thrown when a model call would exceed its configured budget limit.</summary>
public sealed class BudgetExceededException : InvalidOperationException
{
    /// <summary>Stable machine-readable error code (<c>budget_exceeded</c>).</summary>
    public const string DefaultErrorCode = "budget_exceeded";

    public BudgetExceededException(string scopeKey, decimal estimatedAmount)
        : base($"Budget limit exceeded for scope '{scopeKey}' (estimated cost: {estimatedAmount}).")
    {
        ScopeKey = scopeKey;
        EstimatedAmount = estimatedAmount;
    }

    public string ErrorCode => DefaultErrorCode;
    public string ScopeKey { get; }
    public decimal EstimatedAmount { get; }
}

/// <summary>In-memory configurable price catalog keyed by (provider, model). Unknown entries return <see langword="null"/>.</summary>
public sealed class InMemoryPriceCatalog : IPriceCatalog
{
    private readonly Dictionary<(string Provider, string Model), ModelPrice> _prices = new(PairComparer.Instance);

    public InMemoryPriceCatalog() { }

    public InMemoryPriceCatalog(IEnumerable<KeyValuePair<(string Provider, string Model), ModelPrice>> prices)
    {
        ArgumentNullException.ThrowIfNull(prices);
        foreach (var kv in prices)
            SetPrice(kv.Key.Provider, kv.Key.Model, kv.Value);
    }

    public void SetPrice(string provider, string model, ModelPrice price)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentNullException.ThrowIfNull(price);
        _prices[(provider.Trim(), model.Trim())] = price;
    }

    public ModelPrice? Find(string provider, string model)
    {
        if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(model))
            return null;
        return _prices.TryGetValue((provider.Trim(), model.Trim()), out var price) ? price : null;
    }

    private sealed class PairComparer : IEqualityComparer<(string Provider, string Model)>
    {
        public static readonly PairComparer Instance = new();
        public bool Equals((string Provider, string Model) x, (string Provider, string Model) y) =>
            StringComparer.OrdinalIgnoreCase.Equals(x.Provider, y.Provider) &&
            StringComparer.OrdinalIgnoreCase.Equals(x.Model, y.Model);
        public int GetHashCode((string Provider, string Model) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Provider),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Model));
    }
}

/// <summary>Normalizes usage records and computes costs using <see cref="IPriceCatalog"/>. Unknown models yield <see cref="CostState.Unknown"/> with a <see langword="null"/> cost.</summary>
public sealed class DefaultModelUsageMeter : IModelUsageMeter
{
    private readonly IPriceCatalog _priceCatalog;

    public DefaultModelUsageMeter(IPriceCatalog priceCatalog)
    {
        _priceCatalog = priceCatalog ?? throw new ArgumentNullException(nameof(priceCatalog));
    }

    public ModelUsageEvent Normalize(ModelUsageEvent usage)
    {
        ArgumentNullException.ThrowIfNull(usage);
        usage.Usage.Validate();

        if (usage.CostState == CostState.Known && usage.Cost is not null)
            return usage.Validate();

        var price = _priceCatalog.Find(usage.Provider, usage.Model);
        var q = usage.Usage.Quantity;
        if (price is null || q.Input is null || q.Output is null)
            return (usage with { Cost = null, CostState = CostState.Unknown }).Validate();

        var cost = price.Calculate(usage.Usage);
        return (usage with { Cost = cost, CostState = CostState.Known }).Validate();
    }
}

/// <summary>Configuration for <see cref="MeteringServiceCollectionExtensions.AddOpenConnectMetering"/>.</summary>
public sealed class MeteringOptions
{
    public Dictionary<string, decimal> BudgetLimits { get; } = new(StringComparer.Ordinal);
    public MissingCostPolicy MissingCostPolicy { get; set; } = MissingCostPolicy.TreatAsReserved;
    public Dictionary<(string Provider, string Model), ModelPrice> Prices { get; } = new();

    public MeteringOptions AddPrice(string provider, string model, ModelPrice price)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentNullException.ThrowIfNull(price);
        Prices[(provider.Trim(), model.Trim())] = price;
        return this;
    }

    public MeteringOptions SetTenantBudget(TenantId tenantId, decimal limit, string? scope = null)
    {
        if (limit < 0)
            throw new ArgumentOutOfRangeException(nameof(limit), "Budget limit cannot be negative.");
        BudgetLimits[BudgetScope.ForTenant(tenantId, scope)] = limit;
        return this;
    }
}

/// <summary>Dependency injection registration for OpenConnect usage metering and budget enforcement.</summary>
public static class MeteringServiceCollectionExtensions
{
    /// <summary>Registers <see cref="IPriceCatalog"/>, <see cref="IModelUsageMeter"/>, <see cref="IBudgetGuard"/>, and <see cref="IUsageLedger"/>.</summary>
    public static IServiceCollection AddOpenConnectMetering(
        this IServiceCollection services,
        Action<MeteringOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var options = new MeteringOptions();
        configure?.Invoke(options);

        services.TryAddSingleton<IPriceCatalog>(_ => new InMemoryPriceCatalog(options.Prices));
        services.TryAddSingleton<IModelUsageMeter, DefaultModelUsageMeter>();
        services.TryAddSingleton<IBudgetGuard>(_ => new InMemoryBudgetGuard(options.BudgetLimits, options.MissingCostPolicy));
        services.TryAddSingleton<IUsageLedger, InMemoryUsageLedger>();
        return services;
    }
}
