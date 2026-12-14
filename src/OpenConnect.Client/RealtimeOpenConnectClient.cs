using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Serialization;

namespace OpenConnect.Client;

/// <summary>Optional realtime event transport implemented by the HTTP/WebSocket client.</summary>
public interface IRealtimeOpenConnectClient
{
    IAsyncEnumerable<EventRecord> SubscribeEventsWebSocketAsync(
        SessionId sessionId,
        long afterSequence = 0,
        CancellationToken cancellationToken = default);
}

public partial class OpenConnectClient : IRealtimeOpenConnectClient
{
    public async IAsyncEnumerable<EventRecord> SubscribeEventsWebSocketAsync(
        SessionId sessionId,
        long afterSequence = 0,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (afterSequence < 0)
            throw new ArgumentOutOfRangeException(nameof(afterSequence));

        var targetUri = BuildEventsWebSocketUri(sessionId, afterSequence);
        var canSendCredentials = CanSendWebSocketCredentials(targetUri);

        using var socket = new ClientWebSocket();
        socket.Options.AddSubProtocol("openconnect.v1");
        if (_options?.WebSocketHeaders is not null)
        {
            foreach (var header in _options.WebSocketHeaders)
            {
                if (ShouldSkipWebSocketHeader(header.Key, canSendCredentials, fromDefaultRequestHeaders: false))
                    continue;
                socket.Options.SetRequestHeader(header.Key, header.Value);
            }
        }

        foreach (var header in _httpClient.DefaultRequestHeaders)
        {
            if (string.Equals(header.Key, "Host", StringComparison.OrdinalIgnoreCase))
                continue;
            if (ShouldSkipWebSocketHeader(header.Key, canSendCredentials, fromDefaultRequestHeaders: true))
                continue;
            socket.Options.SetRequestHeader(header.Key, string.Join(", ", header.Value));
        }

        await ApplyWebSocketAuthenticationAsync(socket, canSendCredentials, cancellationToken).ConfigureAwait(false);

        await socket.ConnectAsync(targetUri, cancellationToken).ConfigureAwait(false);
        var buffer = new byte[64 * 1024];
        const int maximumMessageBytes = 1024 * 1024;
        while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
        {
            using var message = new MemoryStream();
            ValueWebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    var closeStatus = socket.CloseStatus;
                    var closeDescription = socket.CloseStatusDescription;
                    await AcknowledgeCloseAsync(socket, closeStatus).ConfigureAwait(false);
                    if (IsNormalCloseStatus(closeStatus))
                        yield break;
                    throw new OpenConnectWebSocketClosedException(closeStatus!.Value, closeDescription);
                }

                if (message.Length + result.Count > maximumMessageBytes)
                    throw new WebSocketException("The session event exceeds the maximum message size.");
                message.Write(buffer, 0, result.Count);
            } while (!result.EndOfMessage);
            if (result.MessageType != WebSocketMessageType.Text)
                continue;

            using var document = JsonDocument.Parse(message.GetBuffer().AsMemory(0, (int)message.Length));
            if (document.RootElement.TryGetProperty("type", out var type) &&
                type.ValueKind == JsonValueKind.String && type.GetString() == "registered")
            {
                yield return new EventRecord(sessionId, 0, "registered", document.RootElement.GetRawText());
                continue;
            }
            var record = document.RootElement.Deserialize<EventRecord>(OpenConnectHttpJson.CreateOptions());
            if (record is not null)
                yield return record;
        }

        if (cancellationToken.IsCancellationRequested)
            cancellationToken.ThrowIfCancellationRequested();

        if (socket.CloseStatus is { } unexpectedStatus && !IsNormalCloseStatus(unexpectedStatus))
            throw new OpenConnectWebSocketClosedException(unexpectedStatus, socket.CloseStatusDescription);

        throw new WebSocketException(
            WebSocketError.ConnectionClosedPrematurely,
            "The OpenConnect event WebSocket closed unexpectedly.");
    }

    internal Uri BuildEventsWebSocketUri(SessionId sessionId, long afterSequence)
    {
        var configuredWebSocketAddress = _options?.WebSocketAddress;
        var baseAddress = configuredWebSocketAddress ?? _httpClient.BaseAddress
            ?? throw new InvalidOperationException("The OpenConnect client requires an HTTP or WebSocket base address for realtime events.");

        if (configuredWebSocketAddress is not null
            && _options is { AllowInsecureHttp: false }
            && !string.Equals(configuredWebSocketAddress.Scheme, "wss", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(configuredWebSocketAddress.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Insecure WebSocket addresses require AllowInsecureHttp to be enabled.");
        }

        var builder = new UriBuilder(baseAddress)
        {
            Scheme = baseAddress.Scheme.ToLowerInvariant() switch
            {
                "https" => "wss",
                "http" => "ws",
                _ => baseAddress.Scheme
            },
            Path = baseAddress.AbsolutePath.TrimEnd('/') + $"/sessions/{sessionId.Value}/events",
            Query = $"after={afterSequence.ToString(CultureInfo.InvariantCulture)}"
        };
        return builder.Uri;
    }

    private bool CanSendWebSocketCredentials(Uri targetUri)
    {
        if (_options is null || _options.AllowCrossOriginWebSocketCredentials)
            return true;

        var apiOrigin = _options.ApiBaseAddress ?? _httpClient.BaseAddress;
        return apiOrigin is null || IsSameOrigin(targetUri, apiOrigin);
    }

    private bool ShouldSkipWebSocketHeader(string headerName, bool canSendCredentials, bool fromDefaultRequestHeaders)
    {
        if (_options is null)
            return false;

        if (string.Equals(headerName, "Authorization", StringComparison.OrdinalIgnoreCase))
        {
            if (_options.Authentication == ClientAuthenticationMode.None)
                return true;
            if (fromDefaultRequestHeaders && _options.Authentication is ClientAuthenticationMode.BearerToken or ClientAuthenticationMode.Cookie)
                return true;
            if (!canSendCredentials)
                return true;
        }

        if (string.Equals(headerName, "Cookie", StringComparison.OrdinalIgnoreCase))
        {
            if (_options.Authentication == ClientAuthenticationMode.None || !canSendCredentials)
                return true;
        }

        return false;
    }

    private async ValueTask ApplyWebSocketAuthenticationAsync(
        ClientWebSocket socket,
        bool canSendCredentials,
        CancellationToken cancellationToken)
    {
        if (_options is null || !canSendCredentials)
            return;

        switch (_options.Authentication)
        {
            case ClientAuthenticationMode.BearerToken:
                var token = await ResolveBearerTokenAsync(cancellationToken).ConfigureAwait(false);
                socket.Options.SetRequestHeader("Authorization", $"Bearer {token}");
                break;

            case ClientAuthenticationMode.Cookie:
                if (_options.Cookies is not null)
                    socket.Options.Cookies = _options.Cookies;
                break;

            case ClientAuthenticationMode.Host:
            case ClientAuthenticationMode.None:
            default:
                break;
        }
    }

    private static bool IsNormalCloseStatus(WebSocketCloseStatus? status) =>
        status is null or WebSocketCloseStatus.NormalClosure or WebSocketCloseStatus.Empty;

    private static async Task AcknowledgeCloseAsync(ClientWebSocket socket, WebSocketCloseStatus? closeStatus)
    {
        if (socket.State != WebSocketState.CloseReceived)
            return;

        try
        {
            using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await socket.CloseOutputAsync(
                closeStatus ?? WebSocketCloseStatus.NormalClosure,
                string.Empty,
                closeCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException or IOException)
        {
        }
    }
}
