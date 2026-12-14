namespace OpenConnect.Components.Contracts;

/// <summary>
/// Allowed primitive value kinds for a model-supplied component parameter.
/// </summary>
public enum OpenConnectComponentParameterKind
{
    String = 0,
    Integer = 1,
    Number = 2,
    Boolean = 3,
    Url = 4,
}

/// <summary>
/// Declares a single parameter that a model-supplied <see cref="ComponentProposal"/>
/// is allowed to bind on a registered component.
/// </summary>
public sealed record OpenConnectComponentParameterDescriptor(
    string Name,
    OpenConnectComponentParameterKind Kind = OpenConnectComponentParameterKind.String,
    bool Required = false,
    bool AllowNull = false,
    int MaxLength = 2000)
{
    public bool IsValid =>
        !string.IsNullOrWhiteSpace(Name)
        && MaxLength > 0
        && MaxLength <= 2000;

    /// <summary>
    /// Validates that a URL parameter value uses only an allow-listed scheme
    /// (<c>http</c>, <c>https</c>, or a relative URI with no scheme prefix).
    /// </summary>
    public static bool IsAllowedUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (char.IsControl(ch))
            {
                return false;
            }
        }

        var trimmed = value.Trim();
        if (trimmed.StartsWith("//", StringComparison.Ordinal) ||
            trimmed.StartsWith("\\\\", StringComparison.Ordinal))
        {
            return false;
        }

        if (trimmed.StartsWith("/", StringComparison.Ordinal))
        {
            return Uri.TryCreate(trimmed, UriKind.Relative, out _);
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var absoluteUri))
        {
            return absoluteUri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
                || absoluteUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase);
        }

        if (!Uri.TryCreate(trimmed, UriKind.Relative, out _))
        {
            return false;
        }

        // Reject scheme-like prefixes before the first path/query/fragment delimiter.
        var delimiterIndex = trimmed.IndexOfAny(['/', '?', '#']);
        var prefix = delimiterIndex >= 0 ? trimmed.AsSpan(0, delimiterIndex) : trimmed.AsSpan();
        return !prefix.Contains(':');
    }
}

/// <summary>
/// Metadata describing a Blazor component that the assistant is allowed to propose.
/// The catalogue is the single allow-list: model output may only reference
/// registered names, never arbitrary Razor, HTML, or JavaScript.
/// Model-supplied parameters are rejected unless explicitly declared in <see cref="Parameters"/>.
/// </summary>
public sealed record OpenConnectComponentDescriptor(
    string Name,
    string Title,
    string Description,
    string? Category = null,
    IReadOnlyList<string>? Tags = null,
    IReadOnlyList<OpenConnectComponentParameterDescriptor>? Parameters = null)
{
    public bool IsValid =>
        !string.IsNullOrWhiteSpace(Name)
        && !string.IsNullOrWhiteSpace(Title)
        && IsValidName(Name)
        && (Parameters is null || Parameters.All(static parameter => parameter is not null && parameter.IsValid));

    /// <summary>
    /// Component names are restricted to a safe slug so they can never carry markup.
    /// </summary>
    public static bool IsValidName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 64)
        {
            return false;
        }

        foreach (var ch in name)
        {
            if (!(char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.'))
            {
                return false;
            }
        }

        return char.IsLetterOrDigit(name[0]) && char.IsLetterOrDigit(name[^1]);
    }
}

/// <summary>
/// Metadata contract for a safe, pre-registered UI component.
/// Implementations live in the Blazor package; this contract must not reference Blazor.
/// </summary>
public interface IOpenConnectComponent
{
    OpenConnectComponentDescriptor Descriptor { get; }
}

/// <summary>
/// A model-proposed UI block. Schema-validated before rendering:
/// only catalogue-registered <see cref="Name"/> values are accepted and
/// parameters are limited to a flat JSON object of primitives.
/// </summary>
public sealed record ComponentProposal(string Name, string? ParametersJson = null)
{
    /// <summary>
    /// Validates the proposal against the allow-list. Returns an error message or null when valid.
    /// </summary>
    public string? Validate(Func<string, bool> isRegistered)
    {
        ArgumentNullException.ThrowIfNull(isRegistered);
        if (!OpenConnectComponentDescriptor.IsValidName(Name))
        {
            return $"Component '{Name}' is not a valid registered component name.";
        }

        if (!isRegistered(Name))
        {
            return $"Component '{Name}' is not registered and cannot be rendered.";
        }

        if (string.IsNullOrWhiteSpace(ParametersJson))
        {
            return null;
        }

        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(ParametersJson);
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
            {
                return "Component parameters must be a JSON object.";
            }

            foreach (var property in doc.RootElement.EnumerateObject())
            {
                var kind = property.Value.ValueKind;
                var allowed = kind is System.Text.Json.JsonValueKind.String
                    or System.Text.Json.JsonValueKind.Number
                    or System.Text.Json.JsonValueKind.True
                    or System.Text.Json.JsonValueKind.False
                    or System.Text.Json.JsonValueKind.Null;
                if (!allowed)
                {
                    return $"Component parameter '{property.Name}' must be a string, number, boolean, or null.";
                }

                if (property.Value.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    var text = property.Value.GetString() ?? string.Empty;
                    if (text.Length > 2000 || text.Contains('<') || text.Contains('>'))
                    {
                        return $"Component parameter '{property.Name}' contains unsupported markup.";
                    }
                }
            }
        }
        catch (System.Text.Json.JsonException)
        {
            return "Component parameters are not valid JSON.";
        }

        return null;
    }
}
