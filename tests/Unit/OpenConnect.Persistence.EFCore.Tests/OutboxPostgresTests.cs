using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using OpenConnect.Persistence.EFCore.Configuration;
using OpenConnect.Persistence.EFCore.Context;
using OpenConnect.Persistence.EFCore.Entities;
using OpenConnect.Persistence.EFCore.Outbox;
using OpenConnect.Persistence.EFCore.Providers;
using OpenConnect.Persistence.EFCore.Stores;
using Xunit;

namespace OpenConnect.Persistence.EFCore.Tests;

public sealed class OutboxPostgresFactAttribute : FactAttribute
{
    public OutboxPostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OPENCONNECT_TEST_OUTBOX_POSTGRES_ADMIN")))
            Skip = "Set OPENCONNECT_TEST_OUTBOX_POSTGRES_ADMIN to a disposable PostgreSQL server with CREATE DATABASE permission.";
    }
}

public sealed class OutboxPostgresTests
{
    [OutboxPostgresFact]
    public async Task Expiry_fences_database_updates_and_transient_failure_remains_retryable()
    {
        var adminOptions = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("OPENCONNECT_TEST_OUTBOX_POSTGRES_ADMIN")) { Pooling = false };
        var database = "oc_outbox_test_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(adminOptions.ConnectionString);
        await admin.OpenAsync();
        var created = false;
        try
        {
            await using (var command = new NpgsqlCommand($"CREATE DATABASE \"{database}\"", admin))
                await command.ExecuteNonQueryAsync();
            created = true;
            var connection = new NpgsqlConnectionStringBuilder(adminOptions.ConnectionString) { Database = database };
            var delay = new DelayUpdate();
            var options = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection.ConnectionString).AddInterceptors(delay).Options;
            var id = Guid.NewGuid();
            await using (var db = new OpenConnectDbContext(options))
            {
                await db.Database.EnsureCreatedAsync();
                await new EfOutboxStore<OpenConnectDbContext>(db).EnqueueAsync(new(id, "event", "payload"));
                var dialect = new OptimisticConcurrencyClaimDialect();
                var claim = Assert.Single(await dialect.ClaimBatchAsync(db, new(1, DateTime.UtcNow.AddMinutes(1), "owner", TimeSpan.FromMilliseconds(300)), CancellationToken.None));
                delay.Enabled = true;
                Assert.False(await dialect.CompleteClaimAsync(db, claim, CancellationToken.None));
                Assert.True(delay.Delayed);
            }
            await using (var db = new OpenConnectDbContext(options))
            {
                var row = await db.Set<OutboxEntity>().SingleAsync(x => x.Id == id);
                Assert.Equal("pending", row.Status);
                var publisher = new FailurePublisher();
                var request = new OutboxClaimRequest(1, DateTime.UtcNow.AddMinutes(1), "retry", TimeSpan.FromMinutes(1));
                Assert.Equal(0, await new EfOutboxDispatcher().ExecuteBatchAsync(db, OpenConnectOutboxClaimStrategy.OptimisticConcurrency, request, publisher, 1, CancellationToken.None));
            }
            await using (var db = new OpenConnectDbContext(options))
            {
                var row = await db.Set<OutboxEntity>().SingleAsync(x => x.Id == id);
                Assert.Equal("pending", row.Status);
                Assert.Equal(1, row.Attempts);
                Assert.Null(row.LeaseOwner);
                row.NextAttemptUtc = DateTime.UtcNow.AddSeconds(-1);
                await db.SaveChangesAsync();
                var request = new OutboxClaimRequest(1, DateTime.UtcNow.AddMinutes(1), "recovered", TimeSpan.FromMinutes(1));
                Assert.Equal(1, await new EfOutboxDispatcher().ExecuteBatchAsync(db, OpenConnectOutboxClaimStrategy.OptimisticConcurrency, request, new SuccessPublisher(), 1, CancellationToken.None));
            }
        }
        finally
        {
            if (created)
            {
                await using var command = new NpgsqlCommand($"DROP DATABASE \"{database}\"", admin);
                await command.ExecuteNonQueryAsync();
            }
        }
    }

    private sealed class FailurePublisher : ICommittedOutboxPublisher
    {
        public Task PublishAsync(string subject, string eventId, string payload, CancellationToken ct = default) => throw new InvalidOperationException("Broker unavailable");
    }

    private sealed class SuccessPublisher : ICommittedOutboxPublisher
    {
        public Task PublishAsync(string subject, string eventId, string payload, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class DelayUpdate : DbCommandInterceptor
    {
        public bool Enabled { get; set; }
        public bool Delayed { get; private set; }
        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Enabled && command.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase))
            {
                Enabled = false;
                Delayed = true;
                await Task.Delay(700, cancellationToken);
            }
            return result;
        }
    }
}
