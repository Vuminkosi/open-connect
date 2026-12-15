using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OpenConnect.Privacy.Tokenization;

namespace OpenConnect.Privacy.Restoration;

/// <summary>Identifies the target destination for token restoration.</summary>
public enum RestorationTarget
{
    /// <summary>Final assistant response presented to the authenticated user.</summary>
    FinalUserOutput,
    /// <summary>Arguments passed to an authorized local/external tool.</summary>
    ToolArguments,
    /// <summary>Internal log or telemetry (never restored).</summary>
    Diagnostics
}

/// <summary>Specifies destination policy and allowed field paths for restoration.</summary>
/// <param name="Target">The destination target.</param>
/// <param name="AllowedFieldPaths">
/// Deny-by-default allowlist of JSON paths when restoring <see cref="RestorationTarget.ToolArguments"/>.
/// Supports top-level property names (<c>email</c>), dotted nested object paths (<c>recipient.email</c>),
/// and non-negative array indices (<c>items[0]</c>, <c>recipients[0].email</c>, <c>matrix[0][1]</c>),
/// with an optional leading <c>$.</c>. Only string leaf values at exact allowlisted paths inside a root JSON object
/// are restored; non-string values, nested children of non-leaf paths, unlisted siblings, non-object roots, and
/// malformed JSON are left unchanged.
/// </param>
public sealed record RestorationContext(RestorationTarget Target, IReadOnlySet<string>? AllowedFieldPaths = null);

/// <summary>Enforces authorized path-specific restoration of tokenized entities.</summary>
public interface ITokenRestorationService
{
    /// <summary>Restores authorized tokens in user output or tool arguments.</summary>
    ValueTask<string> RestoreAsync(string content, PrivacyScope scope, RestorationContext context, CancellationToken cancellationToken = default);
}

/// <summary>Default implementation of <see cref="ITokenRestorationService"/> using an encrypted token vault.</summary>
public sealed class TokenRestorationService(ITokenVault vault) : ITokenRestorationService
{
    private static readonly Regex TokenRegex = new(@"\[OC_[A-Za-z0-9_]+\]", RegexOptions.Compiled);
    private readonly ITokenVault _vault = vault ?? throw new ArgumentNullException(nameof(vault));

    /// <inheritdoc />
    public async ValueTask<string> RestoreAsync(string content, PrivacyScope scope, RestorationContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        if (content.Length == 0)
            return string.Empty;

        // Never restore tokens in diagnostics, logs, or untrusted destinations
        if (context.Target == RestorationTarget.Diagnostics)
        {
            return content;
        }

        if (context.Target == RestorationTarget.FinalUserOutput)
        {
            return await RestoreTokensInTextAsync(content, scope, cancellationToken).ConfigureAwait(false);
        }

        if (context.Target == RestorationTarget.ToolArguments)
        {
            var allowedFields = context.AllowedFieldPaths ?? new HashSet<string>(StringComparer.Ordinal);
            return await RestoreToolArgumentsJsonAsync(content, allowedFields, scope, cancellationToken).ConfigureAwait(false);
        }

        return content;
    }

    private async ValueTask<string> RestoreTokensInTextAsync(string text, PrivacyScope scope, CancellationToken cancellationToken)
    {
        var matches = TokenRegex.Matches(text);
        if (matches.Count == 0)
            return text;

        var sb = new StringBuilder();
        var lastIndex = 0;

        foreach (Match match in matches)
        {
            if (match.Index > lastIndex)
            {
                sb.Append(text, lastIndex, match.Index - lastIndex);
            }

            var token = match.Value;
            // Secrets must never be restored through generic restoration policies (fail closed).
            if (!SecretRestorationGuard.IsRestorable(_vault, token, scope))
            {
                sb.Append(token);
            }
            else
            {
                var resolved = await _vault.ResolveAsync(token, scope, cancellationToken).ConfigureAwait(false);
                sb.Append(resolved ?? token);
            }
            lastIndex = match.Index + match.Length;
        }

        if (lastIndex < text.Length)
        {
            sb.Append(text, lastIndex, text.Length - lastIndex);
        }

        return sb.ToString();
    }

    private async ValueTask<string> RestoreToolArgumentsJsonAsync(string json, IReadOnlySet<string> allowedFields, PrivacyScope scope, CancellationToken cancellationToken)
    {
        try
        {
            var node = JsonNode.Parse(json);
            if (node is JsonObject obj)
            {
                foreach (var path in allowedFields)
                {
                    if (!TryParsePath(path, out var segments))
                        continue;

                    await RestorePathAsync(obj, segments, scope, cancellationToken).ConfigureAwait(false);
                }
                return obj.ToJsonString();
            }
        }
        catch (JsonException)
        {
            // If not JSON, leave unchanged (fail closed)
        }
        return json;
    }

    private async ValueTask RestorePathAsync(JsonObject root, List<PathSegment> segments, PrivacyScope scope, CancellationToken cancellationToken)
    {
        JsonNode? current = root;
        for (var i = 0; i < segments.Count - 1; i++)
        {
            var segment = segments[i];
            if (segment.PropertyName is not null)
            {
                if (current is not JsonObject obj || !obj.TryGetPropertyValue(segment.PropertyName, out current))
                    return;
            }
            else
            {
                if (current is not JsonArray arr || segment.ArrayIndex < 0 || segment.ArrayIndex >= arr.Count)
                    return;
                current = arr[segment.ArrayIndex];
            }
        }

        var leaf = segments[^1];
        if (leaf.PropertyName is not null)
        {
            if (current is JsonObject obj &&
                obj.TryGetPropertyValue(leaf.PropertyName, out var leafNode) &&
                leafNode is JsonValue val &&
                val.TryGetValue<string>(out var strVal))
            {
                var restored = await RestoreTokensInTextAsync(strVal, scope, cancellationToken).ConfigureAwait(false);
                obj[leaf.PropertyName] = restored;
            }
        }
        else
        {
            if (current is JsonArray arr &&
                leaf.ArrayIndex >= 0 &&
                leaf.ArrayIndex < arr.Count &&
                arr[leaf.ArrayIndex] is JsonValue val &&
                val.TryGetValue<string>(out var strVal))
            {
                var restored = await RestoreTokensInTextAsync(strVal, scope, cancellationToken).ConfigureAwait(false);
                arr[leaf.ArrayIndex] = restored;
            }
        }
    }

    private static bool TryParsePath(string? path, out List<PathSegment> segments)
    {
        segments = [];
        if (string.IsNullOrWhiteSpace(path))
            return false;

        var span = path.AsSpan();
        if (span.StartsWith("$.", StringComparison.Ordinal))
            span = span[2..];

        if (span.IsEmpty)
            return false;

        var pos = 0;
        var expectSegment = true;
        while (pos < span.Length)
        {
            if (span[pos] == '.')
            {
                if (expectSegment || pos == span.Length - 1)
                    return false;
                pos++;
                expectSegment = true;
                continue;
            }

            if (span[pos] == '[')
            {
                if (segments.Count == 0)
                    return false;
                var close = span[pos..].IndexOf(']');
                if (close <= 1)
                    return false;
                var indexSpan = span.Slice(pos + 1, close - 1);
                if (!int.TryParse(indexSpan, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var index) || index < 0)
                    return false;
                segments.Add(new PathSegment(null, index));
                pos += close + 1;
                expectSegment = false;
                continue;
            }

            if (!expectSegment)
                return false;

            var start = pos;
            while (pos < span.Length && span[pos] is not ('.' or '[' or ']'))
                pos++;

            if (pos == start || (pos < span.Length && span[pos] == ']'))
                return false;

            var name = span.Slice(start, pos - start).ToString();
            if (string.IsNullOrWhiteSpace(name))
                return false;

            segments.Add(new PathSegment(name, -1));
            expectSegment = false;
        }

        return !expectSegment && segments.Count > 0;
    }

    private readonly record struct PathSegment(string? PropertyName, int ArrayIndex);
}
