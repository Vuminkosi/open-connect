using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenConnect.Abstractions.Persistence;
using OpenConnect.Persistence.EFCore.Configuration;

namespace OpenConnect.Persistence.EFCore.Stores;

/// <summary>
/// Opt-in hosted service that periodically purges expired privacy token rows from the EF Core store
/// in bounded, cancellation-aware batches.
/// </summary>
/// <typeparam name="TContext">The application or OpenConnect EF Core <see cref="DbContext"/> type.</typeparam>
public sealed class EfPrivacyTokenPurgeService<TContext>(
    IServiceScopeFactory scopeFactory,
    IOptions<PrivacyTokenPurgeOptions> options,
    ILogger<EfPrivacyTokenPurgeService<TContext>> logger,
    TimeProvider? timeProvider = null) : BackgroundService where TContext : DbContext
{
    private readonly IServiceScopeFactory _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
    private readonly PrivacyTokenPurgeOptions _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
    private readonly ILogger<EfPrivacyTokenPurgeService<TContext>> _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    /// <summary>
    /// Executes a single bounded purge sweep, deleting expired rows (<c>ExpiresUtc &lt;= nowUtc</c>)
    /// in batches of up to <see cref="PrivacyTokenPurgeOptions.BatchSize"/> rows across at most
    /// <see cref="PrivacyTokenPurgeOptions.MaxBatchesPerSweep"/> batches.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The total number of expired privacy token rows deleted during this sweep.</returns>
    public async Task<int> PurgeOnceAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var batchSize = _options.BatchSize;
        var maxBatches = _options.MaxBatchesPerSweep;
        var nowUtc = _timeProvider.GetUtcNow();
        var totalDeleted = 0;

        for (var batch = 0; batch < maxBatches; batch++)
        {
            ct.ThrowIfCancellationRequested();
            await using var scope = _scopeFactory.CreateAsyncScope();
            var vault = scope.ServiceProvider.GetService<IPrivacyTokenVault>();
            if (vault is EfPrivacyTokenVault<TContext> efVault)
            {
                var deleted = await efVault.DeleteExpiredBatchAsync(nowUtc, batchSize, ct).ConfigureAwait(false);
                totalDeleted += deleted;
                if (deleted < batchSize)
                    break;
            }
            else if (vault is not null)
            {
                await vault.DeleteExpiredAsync(nowUtc, ct).ConfigureAwait(false);
                break;
            }
            else
            {
                var db = scope.ServiceProvider.GetRequiredService<TContext>();
                var directVault = new EfPrivacyTokenVault<TContext>(db, _timeProvider);
                var deleted = await directVault.DeleteExpiredBatchAsync(nowUtc, batchSize, ct).ConfigureAwait(false);
                totalDeleted += deleted;
                if (deleted < batchSize)
                    break;
            }
        }

        if (totalDeleted > 0)
            _logger.LogInformation("Purged {DeletedCount} expired privacy token rows.", totalDeleted);

        return totalDeleted;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_options.Interval, _timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                try
                {
                    await PurgeOnceAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Privacy token expiry purge sweep failed.");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
