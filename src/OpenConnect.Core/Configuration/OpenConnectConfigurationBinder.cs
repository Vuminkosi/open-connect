using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace OpenConnect.Core.Configuration;

/// <summary>Binds OpenConnect settings from key-value configuration entries.</summary>
/// <remarks>
/// A host can pass its configuration without adding a configuration-package dependency to Core:
/// <c>OpenConnectConfigurationBinder.Bind(config.AsEnumerable())</c>.
/// Scalars are emitted according to the destination property type on <see cref="OpenConnectOptions"/>:
/// string-typed options preserve numeric- and boolean-looking values verbatim, boolean options
/// accept case-insensitive <c>true</c>/<c>false</c> after trimming, numeric options parse invariant
/// numbers, enum options reject numeric values, and duration options use the invariant constant
/// <see cref="TimeSpan"/> format (<c>hh:mm:ss</c> or <c>d.hh:mm:ss</c>).
/// </remarks>
public static class OpenConnectConfigurationBinder
{
    /// <summary>Creates options from key-value entries below the specified section prefix.</summary>
    /// <param name="configurationValues">Configuration keys and their string values.</param>
    /// <param name="sectionPrefix">The section prefix to bind, defaulting to <c>OpenConnect</c>.</param>
    /// <returns>Bound options, or secure defaults when no matching values exist.</returns>
    /// <exception cref="ArgumentNullException">The entries or prefix are null.</exception>
    /// <exception cref="InvalidOperationException">A matching entry cannot be represented or deserialized.</exception>
    public static OpenConnectOptions Bind(IEnumerable<KeyValuePair<string, string?>> configurationValues, string sectionPrefix = "OpenConnect")
    {
        ArgumentNullException.ThrowIfNull(configurationValues);
        ArgumentNullException.ThrowIfNull(sectionPrefix);

        try
        {
            var root = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var (key, value) in configurationValues)
            {
                if (key.Equals(sectionPrefix, StringComparison.Ordinal))
                {
                    if (value is not null)
                        throw new InvalidOperationException($"Configuration section '{sectionPrefix}' must contain child keys.");
                    continue;
                }

                var prefix = sectionPrefix + ":";
                if (!key.StartsWith(prefix, StringComparison.Ordinal))
                    continue;

                var segments = key[prefix.Length..].Split(':');
                if (segments.Any(string.IsNullOrEmpty))
                    throw new InvalidOperationException($"Configuration section '{sectionPrefix}' contains an invalid key '{key}'.");

                var current = root;
                for (var i = 0; i < segments.Length - 1; i++)
                {
                    if (!current.TryGetValue(segments[i], out var child))
                        current[segments[i]] = child = new Dictionary<string, object?>(StringComparer.Ordinal);
                    current = child as Dictionary<string, object?>
                        ?? throw new InvalidOperationException($"Configuration section '{sectionPrefix}' has conflicting keys at '{key}'.");
                }

                if (!current.TryAdd(segments[^1], value))
                    throw new InvalidOperationException($"Configuration section '{sectionPrefix}' contains duplicate key '{key}'.");
            }

            var json = ToJsonNode(root, typeof(OpenConnectOptions)).ToJsonString();
            var serializerOptions = new JsonSerializerOptions
            {
                PreferredObjectCreationHandling = JsonObjectCreationHandling.Populate,
                UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
            };
            serializerOptions.Converters.Add(new TimeSpanJsonConverter());
            return JsonSerializer.Deserialize<OpenConnectOptions>(json, serializerOptions)
                ?? throw new JsonException("Configuration produced a null options value.");
        }
        catch (JsonException exception)
        {
            var failingKey = FormatConfigurationKey(sectionPrefix, exception.Path);
            var message = failingKey is not null
                ? $"Configuration key '{failingKey}' in section '{sectionPrefix}' contains an invalid value."
                : $"Configuration section '{sectionPrefix}' contains invalid values.";
            throw new InvalidOperationException(message, exception);
        }
    }

    private static JsonNode ToJsonNode(Dictionary<string, object?> values, Type? targetType)
    {
        var unwrapped = targetType is null ? null : Nullable.GetUnderlyingType(targetType) ?? targetType;

        if (values.Count > 0 && values.Keys.All(key => int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out _)) &&
            values.Keys.Select(key => int.Parse(key, CultureInfo.InvariantCulture)).Order().SequenceEqual(Enumerable.Range(0, values.Count)))
        {
            var elementType = ResolveSequenceElementType(unwrapped);
            return new JsonArray(values.OrderBy(pair => int.Parse(pair.Key, CultureInfo.InvariantCulture))
                .Select(pair => ToJsonValue(pair.Value, elementType)).ToArray());
        }

        var dictionaryValueType = ResolveDictionaryValueType(unwrapped);
        var result = new JsonObject();
        foreach (var (key, value) in values)
        {
            var childType = dictionaryValueType ?? ResolvePropertyType(unwrapped, key);
            result[key] = ToJsonValue(value, childType);
        }
        return result;
    }

    private static JsonNode? ToJsonValue(object? value, Type? targetType) => value switch
    {
        Dictionary<string, object?> children => ToJsonNode(children, targetType),
        string text => ToJsonScalar(text, targetType),
        null => null,
        _ => throw new InvalidOperationException("Unexpected configuration value.")
    };

    private static JsonNode ToJsonScalar(string text, Type? targetType)
    {
        var unwrapped = targetType is null ? null : Nullable.GetUnderlyingType(targetType) ?? targetType;

        // String-like properties always preserve the raw configuration text verbatim
        // (including all-digit revisions like "20250101", leading zeros like "0123", or "1e5").
        if (unwrapped == typeof(string) || unwrapped == typeof(Uri) || unwrapped == typeof(TimeSpan))
            return JsonValue.Create(text)!;

        var trimmed = text.Trim();

        if (unwrapped == typeof(bool))
            return bool.TryParse(trimmed, out var boolean) ? JsonValue.Create(boolean)! : JsonValue.Create(text)!;

        if (unwrapped is not null && unwrapped.IsEnum)
        {
            // Preserve numeric-looking enum values as JSON numbers so strict enum converters reject them.
            if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numericEnum))
                return JsonValue.Create(numericEnum)!;
            if (decimal.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var decimalEnum))
                return JsonValue.Create(decimalEnum)!;
            return JsonValue.Create(text)!;
        }

        if (unwrapped is not null && IsNumericType(unwrapped))
        {
            if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var int64Value))
                return JsonValue.Create(int64Value)!;
            if (ulong.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var uint64Value))
                return JsonValue.Create(uint64Value)!;
            if (decimal.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var decimalValue))
                return JsonValue.Create(decimalValue)!;
            if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var doubleValue) && double.IsFinite(doubleValue))
                return JsonValue.Create(doubleValue)!;
            return JsonValue.Create(text)!;
        }

        // Unknown target (e.g. unmapped key or object): leave as string so UnmappedMemberHandling.Disallow
        // or the destination converter produces a clear JsonException with the exact path.
        return JsonValue.Create(text)!;
    }

    private static bool IsNumericType(Type type) =>
        type == typeof(byte) || type == typeof(sbyte) ||
        type == typeof(short) || type == typeof(ushort) ||
        type == typeof(int) || type == typeof(uint) ||
        type == typeof(long) || type == typeof(ulong) ||
        type == typeof(float) || type == typeof(double) ||
        type == typeof(decimal);

    private static Type? ResolvePropertyType(Type? containerType, string key)
    {
        if (containerType is null || containerType.IsPrimitive || containerType == typeof(string))
            return null;

        foreach (var property in containerType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.GetIndexParameters().Length > 0)
                continue;

            var jsonName = property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name;
            if (string.Equals(jsonName ?? property.Name, key, StringComparison.Ordinal))
                return property.PropertyType;
        }

        return null;
    }

    private static Type? ResolveSequenceElementType(Type? type)
    {
        if (type is null || type == typeof(string))
            return null;
        if (type.IsArray)
            return type.GetElementType();
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IEnumerable<>))
            return type.GetGenericArguments()[0];

        foreach (var iface in type.GetInterfaces())
        {
            if (iface.IsGenericType && iface.GetGenericTypeDefinition() == typeof(IEnumerable<>))
                return iface.GetGenericArguments()[0];
        }

        return typeof(IEnumerable).IsAssignableFrom(type) ? typeof(object) : null;
    }

    private static Type? ResolveDictionaryValueType(Type? type)
    {
        if (type is null)
            return null;

        if (type.IsGenericType)
        {
            var definition = type.GetGenericTypeDefinition();
            if (definition == typeof(IDictionary<,>) || definition == typeof(IReadOnlyDictionary<,>) || definition == typeof(Dictionary<,>))
                return type.GetGenericArguments()[1];
        }

        foreach (var iface in type.GetInterfaces())
        {
            if (iface.IsGenericType)
            {
                var definition = iface.GetGenericTypeDefinition();
                if (definition == typeof(IDictionary<,>) || definition == typeof(IReadOnlyDictionary<,>))
                    return iface.GetGenericArguments()[1];
            }
        }

        return null;
    }

    private static string? FormatConfigurationKey(string sectionPrefix, string? jsonPath)
    {
        if (string.IsNullOrWhiteSpace(jsonPath) || jsonPath == "$")
            return null;

        var trimmed = jsonPath.StartsWith("$.", StringComparison.Ordinal)
            ? jsonPath[2..]
            : jsonPath.StartsWith('$')
                ? jsonPath[1..]
                : jsonPath;

        if (trimmed.Length == 0)
            return null;

        var builder = new StringBuilder(sectionPrefix.Length + 1 + trimmed.Length);
        builder.Append(sectionPrefix);
        builder.Append(':');
        for (var i = 0; i < trimmed.Length; i++)
        {
            var ch = trimmed[i];
            if (ch == '.')
            {
                builder.Append(':');
            }
            else if (ch == '[')
            {
                if (builder.Length > 0 && builder[^1] != ':')
                    builder.Append(':');
            }
            else if (ch != ']')
            {
                builder.Append(ch);
            }
        }

        return builder.ToString();
    }
}
