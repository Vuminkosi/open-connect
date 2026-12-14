using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpenConnect.Tools;

internal static class ToolSchemaValidator
{
    private const int MaxDepth = 32;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    private static readonly HashSet<string> ValidTypes = new(StringComparer.Ordinal)
    {
        "string", "number", "integer", "boolean", "object", "array", "null"
    };

    private static readonly HashSet<string> SupportedKeywords = new(StringComparer.Ordinal)
    {
        // Enforced validation keywords
        "type",
        "properties",
        "required",
        "additionalProperties",
        "items",
        "enum",
        "const",
        "minLength",
        "maxLength",
        "pattern",
        "minimum",
        "maximum",
        "exclusiveMinimum",
        "exclusiveMaximum",
        "minItems",
        "maxItems",
        // Annotation-only keywords (allowed, ignored during validation)
        "$schema",
        "$id",
        "title",
        "description",
        "default",
        "examples",
        "$comment",
        "deprecated",
        "readOnly",
        "writeOnly"
    };

    internal static void ValidateSchema(string schema)
    {
        if (string.IsNullOrWhiteSpace(schema))
            throw new ArgumentException("Tool argument schema must describe an object.", nameof(schema));

        using var document = JsonDocument.Parse(schema);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !IsRootObjectType(root))
            throw new ArgumentException("Tool argument schema must describe an object.", nameof(schema));

        ValidateSchemaNode(root, "$", 0);
    }

    internal static void ValidateArguments(string schema, JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
            throw new ToolValidationException("Arguments must be a JSON object.");

        using var parsed = JsonDocument.Parse(schema);
        ValidateValue(parsed.RootElement, arguments, "$", 0);
    }

    private static bool IsRootObjectType(JsonElement root)
    {
        if (!root.TryGetProperty("type", out var type))
            return false;

        if (type.ValueKind == JsonValueKind.String)
            return string.Equals(type.GetString(), "object", StringComparison.Ordinal);

        if (type.ValueKind == JsonValueKind.Array)
        {
            var items = type.EnumerateArray().ToArray();
            return items.Length == 1 &&
                   items[0].ValueKind == JsonValueKind.String &&
                   string.Equals(items[0].GetString(), "object", StringComparison.Ordinal);
        }

        return false;
    }

    private static void ValidateSchemaNode(JsonElement node, string path, int depth)
    {
        if (depth > MaxDepth)
            throw new ArgumentException($"Tool argument schema exceeds maximum nesting depth ({MaxDepth}) at '{path}'.");

        if (node.ValueKind != JsonValueKind.Object)
            throw new ArgumentException($"Schema node at '{path}' must be a JSON object.");

        foreach (var property in node.EnumerateObject())
        {
            if (!SupportedKeywords.Contains(property.Name))
                throw new ArgumentException($"Unsupported JSON Schema keyword '{property.Name}' at '{path}'.");
        }

        if (node.TryGetProperty("type", out var typeProp))
            ValidateTypeKeyword(typeProp, path);

        if (node.TryGetProperty("required", out var requiredProp))
        {
            if (requiredProp.ValueKind != JsonValueKind.Array)
                throw new ArgumentException($"Schema keyword 'required' at '{path}' must be an array of strings.");

            foreach (var entry in requiredProp.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.String)
                    throw new ArgumentException($"Schema keyword 'required' at '{path}' must contain only string entries.");
            }
        }

        if (node.TryGetProperty("properties", out var propertiesProp))
        {
            if (propertiesProp.ValueKind != JsonValueKind.Object)
                throw new ArgumentException($"Schema keyword 'properties' at '{path}' must be an object.");

            foreach (var prop in propertiesProp.EnumerateObject())
                ValidateSchemaNode(prop.Value, $"{path}.{prop.Name}", depth + 1);
        }

        if (node.TryGetProperty("additionalProperties", out var additionalProp))
        {
            if (additionalProp.ValueKind == JsonValueKind.Object)
                ValidateSchemaNode(additionalProp, $"{path}.additionalProperties", depth + 1);
            else if (additionalProp.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new ArgumentException($"Schema keyword 'additionalProperties' at '{path}' must be a boolean or object schema.");
        }

        if (node.TryGetProperty("items", out var itemsProp))
        {
            if (itemsProp.ValueKind == JsonValueKind.Object)
                ValidateSchemaNode(itemsProp, $"{path}[]", depth + 1);
            else if (itemsProp.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new ArgumentException($"Schema keyword 'items' at '{path}' must be a boolean or object schema.");
        }

        if (node.TryGetProperty("enum", out var enumProp))
        {
            if (enumProp.ValueKind != JsonValueKind.Array || enumProp.GetArrayLength() == 0)
                throw new ArgumentException($"Schema keyword 'enum' at '{path}' must be a non-empty array.");
        }

        int? minLength = null;
        if (node.TryGetProperty("minLength", out var minLengthProp))
            minLength = ValidateNonNegativeInt(minLengthProp, "minLength", path);

        int? maxLength = null;
        if (node.TryGetProperty("maxLength", out var maxLengthProp))
            maxLength = ValidateNonNegativeInt(maxLengthProp, "maxLength", path);

        if (minLength.HasValue && maxLength.HasValue && minLength.Value > maxLength.Value)
            throw new ArgumentException($"Schema 'minLength' cannot exceed 'maxLength' at '{path}'.");

        if (node.TryGetProperty("pattern", out var patternProp))
        {
            if (patternProp.ValueKind != JsonValueKind.String)
                throw new ArgumentException($"Schema keyword 'pattern' at '{path}' must be a string.");

            try
            {
                _ = new Regex(patternProp.GetString()!, RegexOptions.CultureInvariant, RegexTimeout);
            }
            catch (ArgumentException ex)
            {
                throw new ArgumentException($"Schema keyword 'pattern' at '{path}' is not a valid regular expression.", ex);
            }
        }

        ValidateOptionalFiniteNumber(node, "minimum", path);
        ValidateOptionalFiniteNumber(node, "maximum", path);
        ValidateOptionalFiniteNumber(node, "exclusiveMinimum", path);
        ValidateOptionalFiniteNumber(node, "exclusiveMaximum", path);

        int? minItems = null;
        if (node.TryGetProperty("minItems", out var minItemsProp))
            minItems = ValidateNonNegativeInt(minItemsProp, "minItems", path);

        int? maxItems = null;
        if (node.TryGetProperty("maxItems", out var maxItemsProp))
            maxItems = ValidateNonNegativeInt(maxItemsProp, "maxItems", path);

        if (minItems.HasValue && maxItems.HasValue && minItems.Value > maxItems.Value)
            throw new ArgumentException($"Schema 'minItems' cannot exceed 'maxItems' at '{path}'.");
    }

    private static void ValidateTypeKeyword(JsonElement typeProp, string path)
    {
        if (typeProp.ValueKind == JsonValueKind.String)
        {
            var typeName = typeProp.GetString();
            if (typeName is null || !ValidTypes.Contains(typeName))
                throw new ArgumentException($"Unknown JSON Schema type '{typeName}' at '{path}'.");
            return;
        }

        if (typeProp.ValueKind == JsonValueKind.Array)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in typeProp.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                    throw new ArgumentException($"Schema keyword 'type' array at '{path}' must contain only strings.");
                var typeName = item.GetString()!;
                if (!ValidTypes.Contains(typeName))
                    throw new ArgumentException($"Unknown JSON Schema type '{typeName}' at '{path}'.");
                if (!seen.Add(typeName))
                    throw new ArgumentException($"Duplicate JSON Schema type '{typeName}' at '{path}'.");
            }

            if (seen.Count == 0)
                throw new ArgumentException($"Schema keyword 'type' array at '{path}' must not be empty.");
            return;
        }

        throw new ArgumentException($"Schema keyword 'type' at '{path}' must be a string or an array of strings.");
    }

    private static int ValidateNonNegativeInt(JsonElement element, string keyword, string path)
    {
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out var value) || value < 0)
            throw new ArgumentException($"Schema keyword '{keyword}' at '{path}' must be a non-negative integer.");
        return value;
    }

    private static void ValidateOptionalFiniteNumber(JsonElement node, string keyword, string path)
    {
        if (!node.TryGetProperty(keyword, out var prop))
            return;
        if (prop.ValueKind != JsonValueKind.Number || !prop.TryGetDouble(out var value) || !double.IsFinite(value))
            throw new ArgumentException($"Schema keyword '{keyword}' at '{path}' must be a finite number.");
    }

    private static void ValidateValue(JsonElement schemaNode, JsonElement value, string path, int depth)
    {
        if (depth > MaxDepth)
            throw new ToolValidationException($"Argument at '{path}' exceeds maximum nesting depth ({MaxDepth}).");

        if (schemaNode.TryGetProperty("type", out var typeProp) && !MatchesTypeKeyword(typeProp, value))
            throw new ToolValidationException($"Argument '{path}' has an invalid type.");

        if (schemaNode.TryGetProperty("const", out var constProp) && !JsonEquals(value, constProp))
            throw new ToolValidationException($"Argument '{path}' does not match the required constant value.");

        if (schemaNode.TryGetProperty("enum", out var enumProp))
        {
            var matched = false;
            foreach (var allowed in enumProp.EnumerateArray())
            {
                if (JsonEquals(value, allowed))
                {
                    matched = true;
                    break;
                }
            }

            if (!matched)
                throw new ToolValidationException($"Argument '{path}' is not one of the allowed enum values.");
        }

        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                ValidateStringConstraints(schemaNode, value.GetString()!, path);
                break;

            case JsonValueKind.Number:
                ValidateNumberConstraints(schemaNode, value, path);
                break;

            case JsonValueKind.Object:
                ValidateObjectConstraints(schemaNode, value, path, depth);
                break;

            case JsonValueKind.Array:
                ValidateArrayConstraints(schemaNode, value, path, depth);
                break;
        }
    }

    private static void ValidateStringConstraints(JsonElement schemaNode, string text, string path)
    {
        if (schemaNode.TryGetProperty("minLength", out var minLengthProp))
        {
            var minLength = minLengthProp.GetInt32();
            if (text.EnumerateRunes().Count() < minLength)
                throw new ToolValidationException($"Argument '{path}' is shorter than minimum length {minLength}.");
        }

        if (schemaNode.TryGetProperty("maxLength", out var maxLengthProp))
        {
            var maxLength = maxLengthProp.GetInt32();
            if (text.EnumerateRunes().Count() > maxLength)
                throw new ToolValidationException($"Argument '{path}' exceeds maximum length {maxLength}.");
        }

        if (schemaNode.TryGetProperty("pattern", out var patternProp))
        {
            var pattern = patternProp.GetString()!;
            try
            {
                if (!Regex.IsMatch(text, pattern, RegexOptions.CultureInvariant, RegexTimeout))
                    throw new ToolValidationException($"Argument '{path}' does not match required pattern.");
            }
            catch (RegexMatchTimeoutException)
            {
                throw new ToolValidationException($"Argument '{path}' failed pattern validation (timeout).");
            }
        }
    }

    private static void ValidateNumberConstraints(JsonElement schemaNode, JsonElement value, string path)
    {
        if (schemaNode.TryGetProperty("minimum", out var minProp) && CompareNumbers(value, minProp) < 0)
            throw new ToolValidationException($"Argument '{path}' is less than minimum {minProp.GetRawText()}.");

        if (schemaNode.TryGetProperty("exclusiveMinimum", out var exMinProp) && CompareNumbers(value, exMinProp) <= 0)
            throw new ToolValidationException($"Argument '{path}' must be greater than {exMinProp.GetRawText()}.");

        if (schemaNode.TryGetProperty("maximum", out var maxProp) && CompareNumbers(value, maxProp) > 0)
            throw new ToolValidationException($"Argument '{path}' exceeds maximum {maxProp.GetRawText()}.");

        if (schemaNode.TryGetProperty("exclusiveMaximum", out var exMaxProp) && CompareNumbers(value, exMaxProp) >= 0)
            throw new ToolValidationException($"Argument '{path}' must be less than {exMaxProp.GetRawText()}.");
    }

    private static void ValidateObjectConstraints(JsonElement schemaNode, JsonElement value, string path, int depth)
    {
        if (schemaNode.TryGetProperty("required", out var reqProp) && reqProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in reqProp.EnumerateArray())
            {
                var name = entry.GetString()!;
                if (!value.TryGetProperty(name, out _))
                    throw new ToolValidationException($"Required argument '{FormatChildPath(path, name)}' is missing.");
            }
        }

        var hasProperties = schemaNode.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object;
        var hasAdditional = schemaNode.TryGetProperty("additionalProperties", out var additionalProperties);

        foreach (var argument in value.EnumerateObject())
        {
            var childPath = FormatChildPath(path, argument.Name);
            if (hasProperties && properties.TryGetProperty(argument.Name, out var definition))
            {
                ValidateValue(definition, argument.Value, childPath, depth + 1);
                continue;
            }

            if (hasAdditional)
            {
                if (additionalProperties.ValueKind == JsonValueKind.False)
                    throw new ToolValidationException($"Argument '{childPath}' is not allowed.");
                if (additionalProperties.ValueKind == JsonValueKind.Object)
                    ValidateValue(additionalProperties, argument.Value, childPath, depth + 1);
            }
        }
    }

    private static void ValidateArrayConstraints(JsonElement schemaNode, JsonElement value, string path, int depth)
    {
        var count = value.GetArrayLength();
        if (schemaNode.TryGetProperty("minItems", out var minItemsProp))
        {
            var minItems = minItemsProp.GetInt32();
            if (count < minItems)
                throw new ToolValidationException($"Argument '{path}' has fewer than minimum {minItems} items.");
        }

        if (schemaNode.TryGetProperty("maxItems", out var maxItemsProp))
        {
            var maxItems = maxItemsProp.GetInt32();
            if (count > maxItems)
                throw new ToolValidationException($"Argument '{path}' exceeds maximum {maxItems} items.");
        }

        if (schemaNode.TryGetProperty("items", out var itemsProp))
        {
            if (itemsProp.ValueKind == JsonValueKind.False && count > 0)
                throw new ToolValidationException($"Argument '{path}' does not allow array items.");

            if (itemsProp.ValueKind == JsonValueKind.Object)
            {
                var index = 0;
                foreach (var item in value.EnumerateArray())
                {
                    ValidateValue(itemsProp, item, $"{path}[{index}]", depth + 1);
                    index++;
                }
            }
        }
    }

    private static bool MatchesTypeKeyword(JsonElement typeProp, JsonElement value)
    {
        if (typeProp.ValueKind == JsonValueKind.String)
            return MatchesSingleType(typeProp.GetString(), value);

        if (typeProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in typeProp.EnumerateArray())
            {
                if (entry.ValueKind == JsonValueKind.String && MatchesSingleType(entry.GetString(), value))
                    return true;
            }
            return false;
        }

        return false;
    }

    private static bool MatchesSingleType(string? type, JsonElement value) => type switch
    {
        "string" => value.ValueKind == JsonValueKind.String,
        "number" => value.ValueKind == JsonValueKind.Number,
        "integer" => value.ValueKind == JsonValueKind.Number && IsJsonInteger(value),
        "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "object" => value.ValueKind == JsonValueKind.Object,
        "array" => value.ValueKind == JsonValueKind.Array,
        "null" => value.ValueKind == JsonValueKind.Null,
        _ => false
    };

    private static bool IsJsonInteger(JsonElement value)
    {
        if (value.TryGetInt64(out _))
            return true;
        if (value.TryGetDecimal(out var dec))
            return dec == decimal.Truncate(dec);
        return false;
    }

    private static int CompareNumbers(JsonElement left, JsonElement right)
    {
        if (left.TryGetDecimal(out var leftDec) && right.TryGetDecimal(out var rightDec))
            return leftDec.CompareTo(rightDec);
        return left.GetDouble().CompareTo(right.GetDouble());
    }

    private static bool JsonEquals(JsonElement left, JsonElement right)
    {
        if (left.ValueKind == JsonValueKind.Number && right.ValueKind == JsonValueKind.Number)
            return CompareNumbers(left, right) == 0;

        if (left.ValueKind != right.ValueKind)
            return false;

        switch (left.ValueKind)
        {
            case JsonValueKind.String:
                return string.Equals(left.GetString(), right.GetString(), StringComparison.Ordinal);

            case JsonValueKind.True:
            case JsonValueKind.False:
            case JsonValueKind.Null:
                return true;

            case JsonValueKind.Array:
                if (left.GetArrayLength() != right.GetArrayLength())
                    return false;
                using (var leftEnum = left.EnumerateArray())
                using (var rightEnum = right.EnumerateArray())
                {
                    while (leftEnum.MoveNext() && rightEnum.MoveNext())
                    {
                        if (!JsonEquals(leftEnum.Current, rightEnum.Current))
                            return false;
                    }
                }
                return true;

            case JsonValueKind.Object:
                var leftCount = 0;
                foreach (var prop in left.EnumerateObject())
                {
                    leftCount++;
                    if (!right.TryGetProperty(prop.Name, out var rightProp) || !JsonEquals(prop.Value, rightProp))
                        return false;
                }
                var rightCount = 0;
                foreach (var _ in right.EnumerateObject())
                    rightCount++;
                return leftCount == rightCount;

            default:
                return false;
        }
    }

    private static string FormatChildPath(string parentPath, string propertyName) =>
        parentPath == "$" ? propertyName : $"{parentPath}.{propertyName}";
}
