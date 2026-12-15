using System.Net.WebSockets;

namespace OpenConnect.Client;

/// <summary>
/// Exception thrown when an OpenConnect realtime WebSocket stream is closed by the server
/// with a close status other than <see cref="WebSocketCloseStatus.NormalClosure"/> (or
/// <see cref="WebSocketCloseStatus.Empty"/>).
/// </summary>
public sealed class OpenConnectWebSocketClosedException : Exception
{
    /// <summary>Maximum number of characters preserved from the server's close description.</summary>
    public const int MaxCloseDescriptionLength = 256;

    public OpenConnectWebSocketClosedException(WebSocketCloseStatus closeStatus, string? closeStatusDescription)
        : base(FormatMessage(closeStatus, BoundDescription(closeStatusDescription)))
    {
        CloseStatus = closeStatus;
        CloseStatusDescription = BoundDescription(closeStatusDescription);
    }

    /// <summary>Close status code sent by the server.</summary>
    public WebSocketCloseStatus CloseStatus { get; }

    /// <summary>Sanitized, length-bounded close description sent by the server, if any.</summary>
    public string? CloseStatusDescription { get; }

    private static string? BoundDescription(string? description)
    {
        if (string.IsNullOrWhiteSpace(description))
            return null;

        var trimmed = description.Trim();
        var length = Math.Min(trimmed.Length, MaxCloseDescriptionLength);
        var buffer = new char[length];
        for (var i = 0; i < length; i++)
        {
            var ch = trimmed[i];
            buffer[i] = char.IsControl(ch) ? ' ' : ch;
        }

        return new string(buffer);
    }

    private static string FormatMessage(WebSocketCloseStatus closeStatus, string? boundedDescription) =>
        string.IsNullOrEmpty(boundedDescription)
            ? $"The OpenConnect event WebSocket closed with status {closeStatus} ({(int)closeStatus})."
            : $"The OpenConnect event WebSocket closed with status {closeStatus} ({(int)closeStatus}): {boundedDescription}";
}
