using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using OpenConnect.Abstractions;
using OpenConnect.Metering;

namespace OpenConnect.Agents.Execution;

/// <summary>Configuration for <see cref="MeteredChatClient"/>.</summary>
public sealed record MeteredChatClientOptions(
    string Provider,
    string DefaultModel,
    TenantId TenantId,
    decimal EstimatedCostPerCall,
    string? Scope = null)
{
    /// <summary>Optional deterministic event-id factory (useful for idempotent retries and tests).</summary>
    public Func<Ulid>? EventIdFactory { get; init; }

    /// <summary>Resolved tenant-scoped budget key.</summary>
    public string ScopeKey => BudgetScope.ForTenant(TenantId, Scope);
}

/// <summary>
/// Chat-client decorator (intended to sit after <see cref="FirewallGuardedChatClient"/> so egress screening runs first)
/// that reserves budget before invoking the inner provider, normalizes usage (streaming and non-streaming),
/// appends exactly one content-free <see cref="ModelUsageEvent"/> idempotently by event id, and settles or releases the reservation.
/// </summary>
public sealed class MeteredChatClient : DelegatingChatClient
{
    private readonly IBudgetGuard _budgetGuard;
    private readonly IModelUsageMeter _usageMeter;
    private readonly IUsageLedger _usageLedger;
    private readonly MeteredChatClientOptions _options;

    public MeteredChatClient(
        IChatClient innerClient,
        IBudgetGuard budgetGuard,
        IModelUsageMeter usageMeter,
        IUsageLedger usageLedger,
        MeteredChatClientOptions options)
        : base(innerClient ?? throw new ArgumentNullException(nameof(innerClient)))
    {
        _budgetGuard = budgetGuard ?? throw new ArgumentNullException(nameof(budgetGuard));
        _usageMeter = usageMeter ?? throw new ArgumentNullException(nameof(usageMeter));
        _usageLedger = usageLedger ?? throw new ArgumentNullException(nameof(usageLedger));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        ArgumentException.ThrowIfNullOrWhiteSpace(_options.Provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(_options.DefaultModel);
        if (_options.EstimatedCostPerCall < 0)
            throw new ArgumentOutOfRangeException(nameof(options), "EstimatedCostPerCall cannot be negative.");
    }

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var reservation = ReserveOrThrow();
        try
        {
            var response = await base.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
            var model = ResolveModel(response.ModelId, options?.ModelId);
            await RecordAndSettleAsync(reservation, model, response.Usage, cancellationToken).ConfigureAwait(false);
            return response;
        }
        catch
        {
            _budgetGuard.Release(reservation);
            throw;
        }
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var reservation = ReserveOrThrow();
        var settled = false;
        UsageDetails? accumulatedUsage = null;
        string? observedModel = null;

        try
        {
            await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken)
                               .WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                if (!string.IsNullOrWhiteSpace(update.ModelId))
                    observedModel = update.ModelId;

                foreach (var content in update.Contents)
                {
                    if (content is UsageContent usageContent && usageContent.Details is not null)
                    {
                        accumulatedUsage = MergeUsage(accumulatedUsage, usageContent.Details);
                    }
                }

                yield return update;
            }

            var model = ResolveModel(observedModel, options?.ModelId);
            await RecordAndSettleAsync(reservation, model, accumulatedUsage, cancellationToken).ConfigureAwait(false);
            settled = true;
        }
        finally
        {
            if (!settled)
                _budgetGuard.Release(reservation);
        }
    }

    private BudgetReservation ReserveOrThrow()
    {
        var scopeKey = _options.ScopeKey;
        var reservation = _budgetGuard.TryReserve(scopeKey, _options.EstimatedCostPerCall);
        if (reservation is null)
            throw new BudgetExceededException(scopeKey, _options.EstimatedCostPerCall);
        return reservation;
    }

    private string ResolveModel(string? responseModel, string? requestModel) =>
        !string.IsNullOrWhiteSpace(responseModel)
            ? responseModel
            : !string.IsNullOrWhiteSpace(requestModel)
                ? requestModel
                : _options.DefaultModel;

    private async Task RecordAndSettleAsync(
        BudgetReservation reservation,
        string model,
        UsageDetails? details,
        CancellationToken cancellationToken)
    {
        var hasProviderUsage = details is not null && (details.InputTokenCount is not null || details.OutputTokenCount is not null);
        var quantity = hasProviderUsage
            ? new UsageQuantity(details!.InputTokenCount, details.OutputTokenCount)
            : new UsageQuantity(null, null);
        var provenance = hasProviderUsage ? UsageProvenance.ProviderReported : UsageProvenance.Unavailable;

        var eventId = _options.EventIdFactory is not null ? _options.EventIdFactory() : Ulid.NewUlid();
        var attemptId = _options.EventIdFactory is not null ? eventId : Ulid.NewUlid();
        var raw = new ModelUsageEvent(
            eventId,
            attemptId,
            _options.Provider,
            model,
            new NormalizedUsage(quantity),
            Cost: null,
            CostState.Unknown,
            provenance)
        {
            TenantId = _options.TenantId
        };

        var normalized = _usageMeter.Normalize(raw);
        var appended = await _usageLedger.AppendAsync(normalized, cancellationToken).ConfigureAwait(false);
        if (appended)
            _budgetGuard.Settle(reservation, normalized.Cost);
        else
            _budgetGuard.Release(reservation);
    }

    private static UsageDetails MergeUsage(UsageDetails? existing, UsageDetails incoming)
    {
        if (existing is null)
        {
            return new UsageDetails
            {
                InputTokenCount = incoming.InputTokenCount,
                OutputTokenCount = incoming.OutputTokenCount,
                TotalTokenCount = incoming.TotalTokenCount
            };
        }

        return new UsageDetails
        {
            InputTokenCount = AddNullable(existing.InputTokenCount, incoming.InputTokenCount),
            OutputTokenCount = AddNullable(existing.OutputTokenCount, incoming.OutputTokenCount),
            TotalTokenCount = AddNullable(existing.TotalTokenCount, incoming.TotalTokenCount)
        };
    }

    private static long? AddNullable(long? a, long? b) =>
        a is null && b is null ? null : (a ?? 0) + (b ?? 0);
}
