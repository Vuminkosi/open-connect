namespace OpenConnect.Components.Blazor.Voice;

/// <summary>Configuration for the Blazor Server same-origin voice WebSocket bridge.</summary>
public sealed class OpenConnectVoiceBridgeOptions
{
    public Uri? GatewayBaseAddress { get; set; }

    /// <summary>Apply configured trusted forwarded headers before the bridge processes a request.</summary>
    public bool ApplyForwardedHeaders { get; set; }

    /// <summary>
    /// Allows plain HTTP WebSocket upgrades on loopback hosts (<c>localhost</c>, <c>127.0.0.1</c>, <c>::1</c>)
    /// while still enforcing HTTPS for all non-loopback hosts. Defaults to <see langword="true"/>.
    /// </summary>
    public bool AllowLoopbackHttp { get; set; } = true;

    /// <summary>
    /// Opts in to a non-loopback plain-HTTP <see cref="GatewayBaseAddress"/>. Intended only for a private
    /// docker-network gateway where TLS is provided by the surrounding network; never enable this for a public
    /// endpoint. Defaults to <see langword="false"/>.
    /// </summary>
    public bool AllowInsecureHttp { get; set; }

    /// <summary>
    /// Maximum inclusive size in bytes of a single relayed WebSocket message in <c>openconnect.voice.v2</c>.
    /// Messages of exactly <see cref="MaxFrameBytes"/> bytes (single-chunk or multi-chunk) are accepted;
    /// larger messages close both sockets with <c>MessageTooBig</c> (1009).
    /// </summary>
    public int MaxFrameBytes { get; set; } = 96 * 1024;

    /// <summary>
    /// Maximum cumulative client-to-gateway binary audio bytes allowed for an <c>openconnect.voice.v1</c> session.
    /// Exceeding this limit closes both sockets with <c>PolicyViolation</c> (1008).
    /// </summary>
    public long MaxAudioBytes { get; set; } = 32 * 1024 * 1024;

    /// <summary>
    /// Maximum cumulative client-to-gateway binary audio bytes allowed within
    /// <see cref="RollingSessionWindowSeconds"/> for persistent <c>openconnect.voice.v2</c> sessions.
    /// </summary>
    public long MaxRollingSessionAudioBytes { get; set; } = 64L * 1024 * 1024;

    /// <summary>
    /// Rolling time window in seconds over which <see cref="MaxRollingSessionAudioBytes"/> is enforced
    /// for <c>openconnect.voice.v2</c> sessions.
    /// </summary>
    public int RollingSessionWindowSeconds { get; set; } = 300;

    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(10);

    internal void Validate()
    {
        // AllowInsecureHttp is a deliberate opt-in for a private docker-network gateway only: TLS is provided by
        // the surrounding network, so this must never be enabled for a public endpoint. Without it, non-loopback
        // HTTP is still rejected.
        var validGateway = GatewayBaseAddress is { IsAbsoluteUri: true } &&
            (GatewayBaseAddress.Scheme == Uri.UriSchemeHttps ||
             (GatewayBaseAddress.Scheme == Uri.UriSchemeHttp &&
              (GatewayBaseAddress.IsLoopback || AllowInsecureHttp))) &&
            string.IsNullOrEmpty(GatewayBaseAddress.UserInfo) &&
            string.IsNullOrEmpty(GatewayBaseAddress.Query) &&
            string.IsNullOrEmpty(GatewayBaseAddress.Fragment);

        if (!validGateway)
        {
            throw new InvalidOperationException(
                "OpenConnectVoiceBridgeOptions.GatewayBaseAddress must be an absolute HTTPS URI (or loopback HTTP URI for local development, or a non-loopback HTTP URI when AllowInsecureHttp is enabled) without credentials, query, or fragment.");
        }

        if (MaxFrameBytes is < 1024 or > 1024 * 1024)
            throw new InvalidOperationException("OpenConnectVoiceBridgeOptions.MaxFrameBytes must be between 1024 and 1048576.");

        if (MaxAudioBytes is < 1024 or > 128L * 1024 * 1024)
            throw new InvalidOperationException("OpenConnectVoiceBridgeOptions.MaxAudioBytes must be between 1024 and 134217728.");

        if (MaxRollingSessionAudioBytes is < 1024 or > 512L * 1024 * 1024)
            throw new InvalidOperationException("OpenConnectVoiceBridgeOptions.MaxRollingSessionAudioBytes must be between 1024 and 536870912.");

        if (RollingSessionWindowSeconds is < 1 or > 3600)
            throw new InvalidOperationException("OpenConnectVoiceBridgeOptions.RollingSessionWindowSeconds must be between 1 and 3600.");

        if (ConnectTimeout <= TimeSpan.Zero || ConnectTimeout > TimeSpan.FromMinutes(1))
            throw new InvalidOperationException("OpenConnectVoiceBridgeOptions.ConnectTimeout must be between 1 ms and 60 seconds.");
    }
}
