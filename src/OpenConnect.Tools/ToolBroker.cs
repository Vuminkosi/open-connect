using System.Text;
using System.Text.Json;
using OpenConnect.Abstractions;

namespace OpenConnect.Tools;

/// <summary>Executes tools only after fresh host authorization, schema validation, and approval checks.</summary>
public sealed class ToolBroker(ToolCatalog catalog, ToolAuthorizationService authorization)
{
    /// <summary>Maximum allowed output size in UTF-8 bytes (default 1 MB). Outputs exceeding this limit throw <see cref="ToolValidationException"/>.</summary>
    public int MaxOutputBytes { get; set; } = 1024 * 1024;

    /// <summary>
    /// Executes a tool after registration, allowlist, policy, schema, and approval checks.
    /// Any agent explicitly allowlisted for the tool in <see cref="ToolCatalog.Register"/> may invoke it
    /// (subject to policy and per-agent approval).
    /// Optional <paramref name="tryReserveToolCall"/> is consulted after single-use approval consumption and
    /// before tool invocation; a <c>false</c> result denies with <see cref="ErrorCodes.ToolNotAllowed"/>
    /// and zero tool side effects. Because the approval is consumed before budget reservation (so replayed
    /// approvals cannot exhaust budget), a denied budget reservation or subsequent tool failure burns the
    /// single-use approval and requires a fresh approval to retry. Intended adapter:
    /// <c>() =&gt; ledger.TryReserveToolCall()</c>. A <c>null</c> delegate leaves invocation unenforced.
    /// </summary>
    public async ValueTask<JsonElement> InvokeAsync(ToolAccessRequest request, JsonElement arguments,
        ToolApproval? approval = null, Func<bool>? tryReserveToolCall = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!catalog.TryGetRegistration(request.ToolId, out var registration))
            throw new ToolAuthorizationException(ErrorCodes.ToolNotAllowed);

        // Every invocation re-checks agent allowlist membership as well as current principal/tenant/task policy.
        if (!catalog.IsAllowedForAgent(request.AgentId, request.ToolId) ||
            !await authorization.IsAllowedAsync(request, cancellationToken).ConfigureAwait(false))
            throw new ToolAuthorizationException(ErrorCodes.ToolNotAllowed);

        ToolSchemaValidator.ValidateArguments(registration.JsonSchema, arguments);
        if ((registration.RequiresApproval && approval is null) ||
            (approval is not null && !await authorization.ConsumeApprovalAsync(approval, request, arguments, cancellationToken).ConfigureAwait(false)))
            throw new ToolAuthorizationException(ErrorCodes.ApprovalRequired);

        // Budget choke point: reservation failure denies before any tool side effect.
        if (tryReserveToolCall is not null && !tryReserveToolCall())
            throw new ToolAuthorizationException(ErrorCodes.ToolNotAllowed);

        using var contextScope = Security.SecurityToolExecutionContextScope.Push(
            new Security.SecurityToolExecutionContext(
                request.TenantId,
                request.PrincipalId,
                request.AgentId,
                request.TaskId));

        var result = await registration.InvokeAsync(arguments, cancellationToken).ConfigureAwait(false);
        ValidateOutput(result);
        return result;
    }

    private void ValidateOutput(JsonElement result)
    {
        if (result.ValueKind == JsonValueKind.Undefined)
            throw new ToolValidationException("Tool output must be valid JSON.");

        var raw = result.GetRawText();
        var utf8ByteCount = Encoding.UTF8.GetByteCount(raw);
        if (utf8ByteCount > MaxOutputBytes)
            throw new ToolValidationException($"Tool output size ({utf8ByteCount} bytes) exceeds configured maximum of {MaxOutputBytes} bytes.");
    }
}

public sealed class ToolAuthorizationException(string errorCode) : Exception(errorCode)
{
    public string ErrorCode { get; } = errorCode;
}

public sealed class ToolValidationException(string message) : Exception(message);
