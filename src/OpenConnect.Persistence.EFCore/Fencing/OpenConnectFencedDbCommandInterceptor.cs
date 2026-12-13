using System.Collections;
using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using OpenConnect.Abstractions;
using OpenConnect.Persistence.EFCore.Context;

namespace OpenConnect.Persistence.EFCore.Fencing;

/// <summary>
/// Explicit opt-in EF Core command interceptor for fenced application DbContext instances (FW-080).
/// Never intercepts OpenConnect control-plane persistence (OpenConnectDbContext) or EF migrations.
/// Enforces authorized operation context, read-only mutation classification (including Reader/Scalar),
/// command timeout, result row/byte bounds, and records completed/failed evidence AFTER provider outcome
/// without ever recording SQL text or parameter values.
/// </summary>
public sealed class OpenConnectFencedDbCommandInterceptor : DbCommandInterceptor
{
    private const long DefaultMaxResultBytes = 16L * 1024 * 1024; // 16 MiB bounded result ceiling

    private static readonly HashSet<string> MutatingSqlKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "INSERT", "UPDATE", "DELETE", "MERGE", "UPSERT", "REPLACE",
        "CREATE", "ALTER", "DROP", "TRUNCATE", "RENAME",
        "GRANT", "REVOKE", "CALL", "EXEC", "EXECUTE",
        "VACUUM", "ATTACH", "DETACH", "PRAGMA", "SET", "COPY", "DO", "LOCK"
    };

    private static readonly HashSet<string> AllowedReadOnlyLeadingKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "WITH", "VALUES"
    };

    private readonly OpenConnectDatabaseFencingOptions _options;
    private readonly IDatabaseFencingContextAccessor _contextAccessor;
    private readonly IDatabaseFencingEvidenceSink _evidenceSink;
    private readonly ISecurityEvidenceSink? _securityEvidenceSink;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<Guid, PendingCommandExecution> _pending = new();

    public OpenConnectFencedDbCommandInterceptor(
        OpenConnectDatabaseFencingOptions options,
        IDatabaseFencingContextAccessor contextAccessor,
        IDatabaseFencingEvidenceSink? evidenceSink = null,
        ISecurityEvidenceSink? securityEvidenceSink = null,
        TimeProvider? timeProvider = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _contextAccessor = contextAccessor ?? throw new ArgumentNullException(nameof(contextAccessor));
        _evidenceSink = evidenceSink ?? NullDatabaseFencingEvidenceSink.Instance;
        _securityEvidenceSink = securityEvidenceSink;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        EnforceSynchronously(command, eventData, isNonQuery: false, commandKind: "reader");
        return base.ReaderExecuting(command, eventData, result);
    }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        await EnforceAsync(command, eventData, isNonQuery: false, commandKind: "reader", cancellationToken).ConfigureAwait(false);
        return await base.ReaderExecutingAsync(command, eventData, result, cancellationToken).ConfigureAwait(false);
    }

    public override DbDataReader ReaderExecuted(
        DbCommand command, CommandExecutedEventData eventData, DbDataReader result)
    {
        if (_pending.TryRemove(eventData.CommandId, out var pending))
        {
            RecordOutcomeSynchronously(pending, outcome: "executed", reasonCode: DatabaseFencingReasonCodes.Allowed);
            return new FencedBoundedDbDataReader(result, pending, this);
        }
        return base.ReaderExecuted(command, eventData, result);
    }

    public override async ValueTask<DbDataReader> ReaderExecutedAsync(
        DbCommand command, CommandExecutedEventData eventData, DbDataReader result,
        CancellationToken cancellationToken = default)
    {
        if (_pending.TryRemove(eventData.CommandId, out var pending))
        {
            await RecordOutcomeAsync(pending, outcome: "executed", reasonCode: DatabaseFencingReasonCodes.Allowed, cancellationToken).ConfigureAwait(false);
            return new FencedBoundedDbDataReader(result, pending, this);
        }
        return await base.ReaderExecutedAsync(command, eventData, result, cancellationToken).ConfigureAwait(false);
    }

    public override InterceptionResult<object> ScalarExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
    {
        EnforceSynchronously(command, eventData, isNonQuery: false, commandKind: "scalar");
        return base.ScalarExecuting(command, eventData, result);
    }

    public override async ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result,
        CancellationToken cancellationToken = default)
    {
        await EnforceAsync(command, eventData, isNonQuery: false, commandKind: "scalar", cancellationToken).ConfigureAwait(false);
        return await base.ScalarExecutingAsync(command, eventData, result, cancellationToken).ConfigureAwait(false);
    }

    public override object? ScalarExecuted(
        DbCommand command, CommandExecutedEventData eventData, object? result)
    {
        if (_pending.TryRemove(eventData.CommandId, out var pending))
        {
            var scalarBytes = EstimateValueBytes(result);
            if (scalarBytes > pending.MaxResultBytes)
            {
                throw DenyBoundedResultSynchronously(pending, "max_bytes_exceeded");
            }
            RecordOutcomeSynchronously(pending, outcome: "executed", reasonCode: DatabaseFencingReasonCodes.Allowed);
        }
        return base.ScalarExecuted(command, eventData, result);
    }

    public override async ValueTask<object?> ScalarExecutedAsync(
        DbCommand command, CommandExecutedEventData eventData, object? result,
        CancellationToken cancellationToken = default)
    {
        if (_pending.TryRemove(eventData.CommandId, out var pending))
        {
            var scalarBytes = EstimateValueBytes(result);
            if (scalarBytes > pending.MaxResultBytes)
            {
                throw await DenyBoundedResultAsync(pending, "max_bytes_exceeded", cancellationToken).ConfigureAwait(false);
            }
            await RecordOutcomeAsync(pending, outcome: "executed", reasonCode: DatabaseFencingReasonCodes.Allowed, cancellationToken).ConfigureAwait(false);
        }
        return await base.ScalarExecutedAsync(command, eventData, result, cancellationToken).ConfigureAwait(false);
    }

    public override InterceptionResult<int> NonQueryExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
    {
        EnforceSynchronously(command, eventData, isNonQuery: true, commandKind: "non_query");
        return base.NonQueryExecuting(command, eventData, result);
    }

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        await EnforceAsync(command, eventData, isNonQuery: true, commandKind: "non_query", cancellationToken).ConfigureAwait(false);
        return await base.NonQueryExecutingAsync(command, eventData, result, cancellationToken).ConfigureAwait(false);
    }

    public override int NonQueryExecuted(
        DbCommand command, CommandExecutedEventData eventData, int result)
    {
        if (_pending.TryRemove(eventData.CommandId, out var pending))
        {
            RecordOutcomeSynchronously(pending, outcome: "executed", reasonCode: DatabaseFencingReasonCodes.Allowed);
        }
        return base.NonQueryExecuted(command, eventData, result);
    }

    public override async ValueTask<int> NonQueryExecutedAsync(
        DbCommand command, CommandExecutedEventData eventData, int result,
        CancellationToken cancellationToken = default)
    {
        if (_pending.TryRemove(eventData.CommandId, out var pending))
        {
            await RecordOutcomeAsync(pending, outcome: "executed", reasonCode: DatabaseFencingReasonCodes.Allowed, cancellationToken).ConfigureAwait(false);
        }
        return await base.NonQueryExecutedAsync(command, eventData, result, cancellationToken).ConfigureAwait(false);
    }

    public override void CommandFailed(DbCommand command, CommandErrorEventData eventData)
    {
        if (_pending.TryRemove(eventData.CommandId, out var pending))
        {
            RecordOutcomeSynchronously(pending, outcome: "failed", reasonCode: "command_failed");
        }
        base.CommandFailed(command, eventData);
    }

    public override async Task CommandFailedAsync(
        DbCommand command, CommandErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        if (_pending.TryRemove(eventData.CommandId, out var pending))
        {
            await RecordOutcomeAsync(pending, outcome: "failed", reasonCode: "command_failed", cancellationToken).ConfigureAwait(false);
        }
        await base.CommandFailedAsync(command, eventData, cancellationToken).ConfigureAwait(false);
    }

    public override void CommandCanceled(DbCommand command, CommandEndEventData eventData)
    {
        if (_pending.TryRemove(eventData.CommandId, out var pending))
        {
            RecordOutcomeSynchronously(pending, outcome: "failed", reasonCode: "command_canceled");
        }
        base.CommandCanceled(command, eventData);
    }

    public override async Task CommandCanceledAsync(
        DbCommand command, CommandEndEventData eventData, CancellationToken cancellationToken = default)
    {
        if (_pending.TryRemove(eventData.CommandId, out var pending))
        {
            await RecordOutcomeAsync(pending, outcome: "failed", reasonCode: "command_canceled", cancellationToken).ConfigureAwait(false);
        }
        await base.CommandCanceledAsync(command, eventData, cancellationToken).ConfigureAwait(false);
    }

    private bool ShouldIntercept(CommandEventData eventData)
    {
        if (eventData.CommandSource == CommandSource.Migrations)
            return false;

        var dbContext = eventData.Context;
        if (dbContext is null || dbContext is OpenConnectDbContext)
            return false;

        if (_options.FencedContextTypes.Count == 0)
            return false;

        return _options.FencedContextTypes.Contains(dbContext.GetType());
    }

    private void EnforceSynchronously(DbCommand command, CommandEventData eventData, bool isNonQuery, string commandKind)
    {
        var task = EnforceAsync(command, eventData, isNonQuery, commandKind, CancellationToken.None);
        if (!task.IsCompletedSuccessfully)
            task.AsTask().GetAwaiter().GetResult();
    }

    private async ValueTask EnforceAsync(
        DbCommand command,
        CommandEventData eventData,
        bool isNonQuery,
        string commandKind,
        CancellationToken cancellationToken)
    {
        if (!ShouldIntercept(eventData))
            return;

        var sw = Stopwatch.StartNew();
        var context = _contextAccessor.Current;
        var operationId = string.IsNullOrWhiteSpace(context?.OperationId) ? "unknown" : context.OperationId;

        if (context is null || context.TenantId.Value == default || context.PrincipalId.Value == default ||
            string.IsNullOrWhiteSpace(context.OperationId))
        {
            throw await DenyAsync(context, operationId, commandKind, _options.PolicyRevision,
                DatabaseFencingReasonCodes.MissingOperationContext, sw, cancellationToken).ConfigureAwait(false);
        }

        if (!_options.TryGetOperation(context.OperationId, out var policy) || policy is null)
        {
            throw await DenyAsync(context, operationId, commandKind, _options.PolicyRevision,
                DatabaseFencingReasonCodes.OperationNotRegistered, sw, cancellationToken).ConfigureAwait(false);
        }

        var policyRevision = string.IsNullOrWhiteSpace(policy.PolicyRevision) ? _options.PolicyRevision : policy.PolicyRevision;

        if (!policy.AllowAnyAuthenticatedTenant && !policy.AllowedTenants.Contains(context.TenantId))
        {
            throw await DenyAsync(context, operationId, commandKind, policyRevision,
                DatabaseFencingReasonCodes.TenantMismatch, sw, cancellationToken).ConfigureAwait(false);
        }

        if (policy.AllowedPrincipals.Count > 0 && !policy.AllowedPrincipals.Contains(context.PrincipalId))
        {
            throw await DenyAsync(context, operationId, commandKind, policyRevision,
                DatabaseFencingReasonCodes.PrincipalMismatch, sw, cancellationToken).ConfigureAwait(false);
        }

        if (policy.ReadOnly && IsPotentiallyMutatingCommand(command, isNonQuery))
        {
            throw await DenyAsync(context, operationId, commandKind, policyRevision,
                DatabaseFencingReasonCodes.WriteNotAllowed, sw, cancellationToken).ConfigureAwait(false);
        }

        var maxTimeout = Math.Min(policy.MaxCommandTimeoutSeconds, _options.DefaultMaxCommandTimeoutSeconds);
        if (maxTimeout <= 0)
            maxTimeout = 15;
        if (command.CommandTimeout <= 0 || command.CommandTimeout > maxTimeout)
            command.CommandTimeout = maxTimeout;

        var maxRows = Math.Min(policy.MaxRows, _options.DefaultMaxRows);
        if (maxRows <= 0)
            maxRows = 500;

        // Defer recording "executed" / "failed" evidence until AFTER provider outcome.
        _pending[eventData.CommandId] = new PendingCommandExecution(
            context,
            operationId,
            commandKind,
            policyRevision,
            command.CommandTimeout,
            maxRows,
            DefaultMaxResultBytes,
            sw);
    }

    internal static bool IsPotentiallyMutatingCommand(DbCommand command, bool isNonQuery)
    {
        if (isNonQuery)
            return true;

        if (command.CommandType != CommandType.Text)
            return true;

        var sql = command.CommandText;
        if (string.IsNullOrWhiteSpace(sql))
            return true;

        var sanitized = StripCommentsAndLiterals(sql);
        if (HasMultipleStatements(sanitized))
            return true;

        var tokens = TokenizeIdentifiers(sanitized);
        if (tokens.Count == 0)
            return true;

        if (!AllowedReadOnlyLeadingKeywords.Contains(tokens[0]))
            return true;

        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (MutatingSqlKeywords.Contains(token))
                return true;

            // Block SELECT ... INTO <table_name> table-creation statements.
            if (string.Equals(token, "INTO", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static string StripCommentsAndLiterals(string sql)
    {
        var sb = new StringBuilder(sql.Length);
        var i = 0;
        var len = sql.Length;
        while (i < len)
        {
            var c = sql[i];
            // Single-line comment --
            if (c == '-' && i + 1 < len && sql[i + 1] == '-')
            {
                sb.Append(' ');
                i += 2;
                while (i < len && sql[i] != '\n')
                    i++;
                continue;
            }
            // Block comment /* ... */
            if (c == '/' && i + 1 < len && sql[i + 1] == '*')
            {
                sb.Append(' ');
                i += 2;
                while (i + 1 < len && !(sql[i] == '*' && sql[i + 1] == '/'))
                    i++;
                i = Math.Min(len, i + 2);
                continue;
            }
            // Single-quoted string literal '...'
            if (c == '\'')
            {
                sb.Append(' ');
                i++;
                while (i < len)
                {
                    if (sql[i] == '\'')
                    {
                        if (i + 1 < len && sql[i + 1] == '\'')
                        {
                            i += 2;
                            continue;
                        }
                        i++;
                        break;
                    }
                    i++;
                }
                continue;
            }
            // Double-quoted identifier "..."
            if (c == '"')
            {
                sb.Append(' ');
                i++;
                while (i < len)
                {
                    if (sql[i] == '"')
                    {
                        if (i + 1 < len && sql[i + 1] == '"')
                        {
                            i += 2;
                            continue;
                        }
                        i++;
                        break;
                    }
                    i++;
                }
                continue;
            }
            // Bracket-quoted identifier [...]
            if (c == '[')
            {
                sb.Append(' ');
                i++;
                while (i < len && sql[i] != ']')
                    i++;
                if (i < len)
                    i++;
                continue;
            }

            sb.Append(c);
            i++;
        }
        return sb.ToString();
    }

    private static bool HasMultipleStatements(string sanitized)
    {
        var firstSemicolon = sanitized.IndexOf(';');
        if (firstSemicolon < 0)
            return false;

        for (var i = firstSemicolon + 1; i < sanitized.Length; i++)
        {
            if (!char.IsWhiteSpace(sanitized[i]) && sanitized[i] != ';')
                return true;
        }
        return false;
    }

    private static List<string> TokenizeIdentifiers(string sanitized)
    {
        var tokens = new List<string>();
        var i = 0;
        var len = sanitized.Length;
        while (i < len)
        {
            if (char.IsLetter(sanitized[i]) || sanitized[i] == '_')
            {
                var start = i;
                while (i < len && (char.IsLetterOrDigit(sanitized[i]) || sanitized[i] == '_'))
                    i++;
                tokens.Add(sanitized.Substring(start, i - start));
            }
            else
            {
                i++;
            }
        }
        return tokens;
    }

    private static long EstimateValueBytes(object? value) => value switch
    {
        null or DBNull => 0L,
        string s => (long)s.Length * 2L,
        byte[] b => b.Length,
        char[] c => (long)c.Length * 2L,
        _ => 16L
    };

    private void RecordOutcomeSynchronously(PendingCommandExecution pending, string outcome, string reasonCode)
    {
        var task = RecordOutcomeAsync(pending, outcome, reasonCode, CancellationToken.None);
        if (!task.IsCompletedSuccessfully)
            task.AsTask().GetAwaiter().GetResult();
    }

    private ValueTask<DatabaseFencingEvidence> RecordOutcomeAsync(
        PendingCommandExecution pending,
        string outcome,
        string reasonCode,
        CancellationToken cancellationToken) =>
        RecordAsync(
            pending.Context,
            pending.OperationId,
            pending.CommandKind,
            pending.PolicyRevision,
            appliedTimeoutSeconds: pending.AppliedTimeoutSeconds,
            maxRows: pending.MaxRows,
            decision: "allow",
            outcome: outcome,
            reasonCode: reasonCode,
            pending.Stopwatch.ElapsedMilliseconds,
            cancellationToken);

    internal DatabaseFencingDeniedException DenyBoundedResultSynchronously(
        PendingCommandExecution pending,
        string reasonCode)
    {
        var task = DenyBoundedResultAsync(pending, reasonCode, CancellationToken.None);
        return task.IsCompletedSuccessfully ? task.Result : task.AsTask().GetAwaiter().GetResult();
    }

    internal async ValueTask<DatabaseFencingDeniedException> DenyBoundedResultAsync(
        PendingCommandExecution pending,
        string reasonCode,
        CancellationToken cancellationToken)
    {
        var evidence = await RecordAsync(
            pending.Context,
            pending.OperationId,
            pending.CommandKind,
            pending.PolicyRevision,
            appliedTimeoutSeconds: pending.AppliedTimeoutSeconds,
            maxRows: pending.MaxRows,
            decision: "block",
            outcome: "prevented",
            reasonCode: reasonCode,
            pending.Stopwatch.ElapsedMilliseconds,
            cancellationToken).ConfigureAwait(false);
        return new DatabaseFencingDeniedException(
            pending.OperationId,
            reasonCode,
            evidence.EventId,
            $"Database fencing denied operation '{pending.OperationId}' ({reasonCode}).");
    }

    private async ValueTask<DatabaseFencingDeniedException> DenyAsync(
        DatabaseFencingOperationContext? context,
        string operationId,
        string commandKind,
        string policyRevision,
        string reasonCode,
        Stopwatch sw,
        CancellationToken cancellationToken)
    {
        var evidence = await RecordAsync(context, operationId, commandKind, policyRevision,
            appliedTimeoutSeconds: 0, maxRows: 0,
            decision: "block", outcome: "prevented", reasonCode: reasonCode,
            sw.ElapsedMilliseconds, cancellationToken).ConfigureAwait(false);
        return new DatabaseFencingDeniedException(
            operationId,
            reasonCode,
            evidence.EventId,
            $"Database fencing denied operation '{operationId}' ({reasonCode}).");
    }

    private async ValueTask<DatabaseFencingEvidence> RecordAsync(
        DatabaseFencingOperationContext? context,
        string operationId,
        string commandKind,
        string policyRevision,
        int appliedTimeoutSeconds,
        int maxRows,
        string decision,
        string outcome,
        string reasonCode,
        long durationMs,
        CancellationToken cancellationToken)
    {
        var evidence = new DatabaseFencingEvidence(
            SchemaVersion: "openconnect.security-evidence.v1",
            EventId: Guid.NewGuid(),
            RequestId: string.IsNullOrWhiteSpace(context?.RequestId) ? Guid.NewGuid().ToString("D") : context.RequestId!,
            TraceId: context?.TraceId ?? Activity.Current?.TraceId.ToString(),
            OccurredAt: _timeProvider.GetUtcNow(),
            Capability: "database-fencing",
            Boundary: "database-command",
            OperationId: operationId,
            CommandKind: commandKind,
            PolicyRevision: policyRevision,
            TenantId: context?.TenantId,
            PrincipalId: context?.PrincipalId,
            AppliedTimeoutSeconds: appliedTimeoutSeconds,
            MaxRows: maxRows,
            Decision: decision,
            EnforcementOutcome: outcome,
            ReasonCode: reasonCode,
            DurationMs: durationMs);

        try
        {
            await _evidenceSink.RecordAsync(evidence, cancellationToken).ConfigureAwait(false);
            if (_securityEvidenceSink is not null)
            {
                var mappedDecision = decision == "allow" ? SecurityEvidenceDecision.Allow : SecurityEvidenceDecision.Block;
                var mappedOutcome = outcome switch
                {
                    "executed" => SecurityEnforcementOutcome.Executed,
                    "prevented" => SecurityEnforcementOutcome.Prevented,
                    _ => SecurityEnforcementOutcome.Unknown
                };
                var inspectionStatus = outcome == "failed"
                    ? SecurityInspectionStatus.Failed
                    : SecurityInspectionStatus.Completed;
                var tenantStr = context is not null && context.TenantId.Value != default ? context.TenantId.Value.ToString() : "unauthenticated";
                var appStr = string.IsNullOrWhiteSpace(context?.ApplicationId) ? "default" : context.ApplicationId!;
                var canonical = SecurityEvidenceEvent.Create(
                    eventId: evidence.EventId,
                    requestId: evidence.RequestId,
                    tenantId: tenantStr,
                    applicationId: appStr,
                    occurredAt: evidence.OccurredAt,
                    capability: "database-fencing",
                    boundary: "database-command",
                    detectorId: "host-database-fencing",
                    detectorVersion: "1.0.0",
                    policyRevision: evidence.PolicyRevision,
                    inspectionStatus: inspectionStatus,
                    decision: mappedDecision,
                    enforcementOutcome: mappedOutcome,
                    reasonCode: evidence.ReasonCode,
                    categoryCounts: null,
                    durationMs: Math.Max(0, evidence.DurationMs),
                    traceId: evidence.TraceId);
                await _securityEvidenceSink.RecordAsync(canonical, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Evidence sink failure must never bypass database fencing.
        }

        return evidence;
    }

    internal sealed record PendingCommandExecution(
        DatabaseFencingOperationContext Context,
        string OperationId,
        string CommandKind,
        string PolicyRevision,
        int AppliedTimeoutSeconds,
        int MaxRows,
        long MaxResultBytes,
        Stopwatch Stopwatch);

    private sealed class FencedBoundedDbDataReader(
        DbDataReader inner,
        PendingCommandExecution pending,
        OpenConnectFencedDbCommandInterceptor interceptor) : DbDataReader
    {
        private int _rowsRead;
        private long _bytesRead;

        public override bool Read()
        {
            if (!inner.Read())
                return false;
            EnforceRowAndByteBoundsSync();
            return true;
        }

        public override async Task<bool> ReadAsync(CancellationToken cancellationToken)
        {
            if (!await inner.ReadAsync(cancellationToken).ConfigureAwait(false))
                return false;
            await EnforceRowAndByteBoundsAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }

        private void EnforceRowAndByteBoundsSync()
        {
            _rowsRead++;
            if (_rowsRead > pending.MaxRows)
                throw interceptor.DenyBoundedResultSynchronously(pending, "max_rows_exceeded");

            _bytesRead += EstimateCurrentRowBytes();
            if (_bytesRead > pending.MaxResultBytes)
                throw interceptor.DenyBoundedResultSynchronously(pending, "max_bytes_exceeded");
        }

        private async ValueTask EnforceRowAndByteBoundsAsync(CancellationToken cancellationToken)
        {
            _rowsRead++;
            if (_rowsRead > pending.MaxRows)
                throw await interceptor.DenyBoundedResultAsync(pending, "max_rows_exceeded", cancellationToken).ConfigureAwait(false);

            _bytesRead += EstimateCurrentRowBytes();
            if (_bytesRead > pending.MaxResultBytes)
                throw await interceptor.DenyBoundedResultAsync(pending, "max_bytes_exceeded", cancellationToken).ConfigureAwait(false);
        }

        private long EstimateCurrentRowBytes()
        {
            long rowBytes = 0;
            var count = inner.FieldCount;
            for (var i = 0; i < count; i++)
            {
                if (!inner.IsDBNull(i))
                    rowBytes += EstimateValueBytes(inner.GetValue(i));
            }
            return rowBytes;
        }

        public override object this[int ordinal] => inner[ordinal];
        public override object this[string name] => inner[name];
        public override int Depth => inner.Depth;
        public override int FieldCount => inner.FieldCount;
        public override bool HasRows => inner.HasRows;
        public override bool IsClosed => inner.IsClosed;
        public override int RecordsAffected => inner.RecordsAffected;
        public override int VisibleFieldCount => inner.VisibleFieldCount;
        public override bool GetBoolean(int ordinal) => inner.GetBoolean(ordinal);
        public override byte GetByte(int ordinal) => inner.GetByte(ordinal);
        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => inner.GetBytes(ordinal, dataOffset, buffer, bufferOffset, length);
        public override char GetChar(int ordinal) => inner.GetChar(ordinal);
        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => inner.GetChars(ordinal, dataOffset, buffer, bufferOffset, length);
        public override string GetDataTypeName(int ordinal) => inner.GetDataTypeName(ordinal);
        public override DateTime GetDateTime(int ordinal) => inner.GetDateTime(ordinal);
        public override decimal GetDecimal(int ordinal) => inner.GetDecimal(ordinal);
        public override double GetDouble(int ordinal) => inner.GetDouble(ordinal);
        public override IEnumerator GetEnumerator() => inner.GetEnumerator();
        public override Type GetFieldType(int ordinal) => inner.GetFieldType(ordinal);
        public override T GetFieldValue<T>(int ordinal) => inner.GetFieldValue<T>(ordinal);
        public override Task<T> GetFieldValueAsync<T>(int ordinal, CancellationToken cancellationToken) => inner.GetFieldValueAsync<T>(ordinal, cancellationToken);
        public override float GetFloat(int ordinal) => inner.GetFloat(ordinal);
        public override Guid GetGuid(int ordinal) => inner.GetGuid(ordinal);
        public override short GetInt16(int ordinal) => inner.GetInt16(ordinal);
        public override int GetInt32(int ordinal) => inner.GetInt32(ordinal);
        public override long GetInt64(int ordinal) => inner.GetInt64(ordinal);
        public override string GetName(int ordinal) => inner.GetName(ordinal);
        public override int GetOrdinal(string name) => inner.GetOrdinal(name);
        public override DataTable? GetSchemaTable() => inner.GetSchemaTable();
        public override Stream GetStream(int ordinal) => inner.GetStream(ordinal);
        public override string GetString(int ordinal) => inner.GetString(ordinal);
        public override TextReader GetTextReader(int ordinal) => inner.GetTextReader(ordinal);
        public override object GetValue(int ordinal) => inner.GetValue(ordinal);
        public override int GetValues(object[] values) => inner.GetValues(values);
        public override bool IsDBNull(int ordinal) => inner.IsDBNull(ordinal);
        public override Task<bool> IsDBNullAsync(int ordinal, CancellationToken cancellationToken) => inner.IsDBNullAsync(ordinal, cancellationToken);
        public override bool NextResult() => inner.NextResult();
        public override Task<bool> NextResultAsync(CancellationToken cancellationToken) => inner.NextResultAsync(cancellationToken);
        public override void Close() => inner.Close();
        public override Task CloseAsync() => inner.CloseAsync();
        protected override void Dispose(bool disposing)
        {
            if (disposing)
                inner.Dispose();
            base.Dispose(disposing);
        }
        public override ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}

/// <summary>Opt-in DbContextOptionsBuilder extension for attaching database fencing to an application DbContext.</summary>
public static class OpenConnectDatabaseFencingExtensions
{
    public static DbContextOptionsBuilder UseOpenConnectDatabaseFencing(
        this DbContextOptionsBuilder optionsBuilder,
        OpenConnectFencedDbCommandInterceptor interceptor)
    {
        ArgumentNullException.ThrowIfNull(optionsBuilder);
        ArgumentNullException.ThrowIfNull(interceptor);
        if (optionsBuilder.Options.ContextType == typeof(OpenConnectDbContext))
            throw new InvalidOperationException("OpenConnect control-plane DbContext must never be attached to application database fencing.");
        return optionsBuilder.AddInterceptors(interceptor);
    }
}
