using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using OpenConnect.Components.Contracts;

namespace OpenConnect.Components.Blazor;

/// <summary>
/// Renders only catalogue-registered components from a validated
/// <see cref="ComponentProposal"/>. Unregistered names, invalid JSON, nested
/// objects, arrays, undeclared parameters, type mismatches, disallowed URL schemes,
/// and markup-bearing values are rejected fail-closed with a neutral message.
/// Model output is never rendered as HTML, Razor, or JavaScript.
/// </summary>
public partial class SafeComponentRenderer : ComponentBase
{
    private const string UnavailableMessage = "This suggestion isn't available.";

    private ErrorBoundary? _errorBoundary;
    private Type? _componentType;
    private string? _error;
    private IDictionary<string, object> _parameters = new Dictionary<string, object>(StringComparer.Ordinal);

    [Inject] private OpenConnectComponentRegistry Registry { get; set; } = default!;

    [Parameter, EditorRequired] public ComponentProposal Proposal { get; set; } = default!;

    protected override void OnParametersSet()
    {
        _errorBoundary?.Recover();
        _componentType = null;
        _parameters = new Dictionary<string, object>(StringComparer.Ordinal);
        _error = null;

        if (Proposal is null)
        {
            _error = UnavailableMessage;
            return;
        }

        var validation = Proposal.Validate(Registry.IsRegistered);
        if (validation is not null)
        {
            _error = UnavailableMessage;
            return;
        }

        if (!Registry.TryResolve(Proposal.Name, out var type, out var descriptor) || type is null || descriptor is null)
        {
            _error = UnavailableMessage;
            return;
        }

        if (!TryBindParameters(type, descriptor, Proposal.ParametersJson, out var boundParameters))
        {
            _error = UnavailableMessage;
            return;
        }

        _componentType = type;
        _parameters = boundParameters;
    }

    private static bool TryBindParameters(
        Type componentType,
        OpenConnectComponentDescriptor descriptor,
        string? json,
        out IDictionary<string, object> boundParameters)
    {
        boundParameters = new Dictionary<string, object>(StringComparer.Ordinal);

        var declared = new Dictionary<string, OpenConnectComponentParameterDescriptor>(StringComparer.Ordinal);
        if (descriptor.Parameters is not null)
        {
            foreach (var parameter in descriptor.Parameters)
            {
                if (parameter is null || !parameter.IsValid || !declared.TryAdd(parameter.Name, parameter))
                {
                    return false;
                }
            }
        }

        var componentProperties = componentType
            .GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .Where(static prop => prop.CanWrite && prop.GetCustomAttribute<ParameterAttribute>() is not null)
            .ToDictionary(static prop => prop.Name, StringComparer.Ordinal);

        var supplied = new HashSet<string>(StringComparer.Ordinal);

        if (!string.IsNullOrWhiteSpace(json))
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            foreach (var property in doc.RootElement.EnumerateObject())
            {
                if (!declared.TryGetValue(property.Name, out var parameterDescriptor))
                {
                    return false;
                }

                if (!componentProperties.TryGetValue(property.Name, out var targetProperty))
                {
                    return false;
                }

                if (!TryCoerceValue(property.Value, parameterDescriptor, targetProperty.PropertyType, out var coercedValue))
                {
                    return false;
                }

                supplied.Add(property.Name);
                boundParameters[property.Name] = coercedValue!;
            }
        }

        foreach (var required in declared.Values)
        {
            if (required.Required && !supplied.Contains(required.Name))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryCoerceValue(
        JsonElement value,
        OpenConnectComponentParameterDescriptor descriptor,
        Type targetType,
        out object? coerced)
    {
        coerced = null;
        var underlyingType = Nullable.GetUnderlyingType(targetType);
        var isNullable = !targetType.IsValueType || underlyingType is not null;
        var effectiveType = underlyingType ?? targetType;

        if (value.ValueKind == JsonValueKind.Null)
        {
            if (!descriptor.AllowNull || !isNullable)
            {
                return false;
            }

            coerced = null;
            return true;
        }

        switch (descriptor.Kind)
        {
            case OpenConnectComponentParameterKind.String:
                if (value.ValueKind != JsonValueKind.String)
                {
                    return false;
                }

                var text = value.GetString() ?? string.Empty;
                if (text.Length > descriptor.MaxLength || text.Contains('<') || text.Contains('>'))
                {
                    return false;
                }

                if (effectiveType != typeof(string) && effectiveType != typeof(object))
                {
                    return false;
                }

                coerced = text;
                return true;

            case OpenConnectComponentParameterKind.Url:
                if (value.ValueKind != JsonValueKind.String)
                {
                    return false;
                }

                var url = value.GetString() ?? string.Empty;
                if (url.Length > descriptor.MaxLength || url.Contains('<') || url.Contains('>') ||
                    !OpenConnectComponentParameterDescriptor.IsAllowedUrl(url))
                {
                    return false;
                }

                if (effectiveType == typeof(string) || effectiveType == typeof(object))
                {
                    coerced = url.Trim();
                    return true;
                }

                if (effectiveType == typeof(Uri))
                {
                    coerced = new Uri(url.Trim(), UriKind.RelativeOrAbsolute);
                    return true;
                }

                return false;

            case OpenConnectComponentParameterKind.Integer:
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var int64Val))
                {
                    return false;
                }

                if (effectiveType == typeof(int) && int64Val is >= int.MinValue and <= int.MaxValue)
                {
                    coerced = (int)int64Val;
                    return true;
                }

                if (effectiveType == typeof(long))
                {
                    coerced = int64Val;
                    return true;
                }

                if (effectiveType == typeof(short) && int64Val is >= short.MinValue and <= short.MaxValue)
                {
                    coerced = (short)int64Val;
                    return true;
                }

                if (effectiveType == typeof(byte) && int64Val is >= byte.MinValue and <= byte.MaxValue)
                {
                    coerced = (byte)int64Val;
                    return true;
                }

                if (effectiveType == typeof(decimal))
                {
                    coerced = (decimal)int64Val;
                    return true;
                }

                if (effectiveType == typeof(double))
                {
                    coerced = (double)int64Val;
                    return true;
                }

                return false;

            case OpenConnectComponentParameterKind.Number:
                if (value.ValueKind != JsonValueKind.Number)
                {
                    return false;
                }

                if (effectiveType == typeof(double) && value.TryGetDouble(out var doubleVal) && double.IsFinite(doubleVal))
                {
                    coerced = doubleVal;
                    return true;
                }

                if (effectiveType == typeof(float) && value.TryGetSingle(out var floatVal) && float.IsFinite(floatVal))
                {
                    coerced = floatVal;
                    return true;
                }

                if (effectiveType == typeof(decimal) && value.TryGetDecimal(out var decimalVal))
                {
                    coerced = decimalVal;
                    return true;
                }

                if (effectiveType == typeof(int) && value.TryGetInt32(out var intVal))
                {
                    coerced = intVal;
                    return true;
                }

                if (effectiveType == typeof(long) && value.TryGetInt64(out var longVal))
                {
                    coerced = longVal;
                    return true;
                }

                return false;

            case OpenConnectComponentParameterKind.Boolean:
                if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False) || effectiveType != typeof(bool))
                {
                    return false;
                }

                coerced = value.ValueKind == JsonValueKind.True;
                return true;

            default:
                return false;
        }
    }
}
