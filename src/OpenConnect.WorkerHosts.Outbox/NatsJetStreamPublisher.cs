using System.Buffers;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;

namespace OpenConnect.WorkerHosts.Outbox;

/// <summary>
/// JetStream publisher with message-id deduplication and PUBACK gating: the awaited
/// publish only returns after the server acknowledges persistence, and
/// <see cref="Transport.Nats.IJetStreamPublisher.PublishAsync"/> callers mark entries
/// delivered only after this returns. Transport-level retries are bounded by
/// <see cref="NatsJSPubOpts"/> defaults; entry retry/backoff stays in the store.
/// </summary>
public sealed class NatsJetStreamPublisher : Transport.Nats.IJetStreamPublisher, IAsyncDisposable
{
    private readonly NatsConnection _connection;
    private readonly NatsJSContext _jetStream;
    private readonly RawBytesSerializer _serializer = new();
    private bool _connected;

    /// <summary>Creates a publisher with default NATS auth and TLS options. Connects lazily on <see cref="ConnectAsync"/>.</summary>
    public NatsJetStreamPublisher(string url, string name)
        : this(new OutboxWorkerOptions { NatsUrl = url }, name)
    {
    }

    /// <summary>Creates a publisher configured from <see cref="OutboxWorkerOptions"/>. Connects lazily on <see cref="ConnectAsync"/>.</summary>
    public NatsJetStreamPublisher(OutboxWorkerOptions options, string name)
        : this(BuildNatsOpts(options, name))
    {
    }

    /// <summary>Creates a publisher from explicit <see cref="NatsOpts"/>. Connects lazily on <see cref="ConnectAsync"/>.</summary>
    public NatsJetStreamPublisher(NatsOpts options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _connection = new NatsConnection(options);
        _jetStream = new NatsJSContext(_connection);
    }

    /// <summary>Gets the effective NATS connection options applied to the underlying client.</summary>
    public NatsOpts ConnectionOptions => _connection.Opts;

    /// <summary>Builds <see cref="NatsOpts"/> from <see cref="OutboxWorkerOptions"/> with fail-closed validation and certificate verification enabled.</summary>
    public static NatsOpts BuildNatsOpts(OutboxWorkerOptions options, string name)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        var failures = new List<string>();
        OutboxWorkerOptionsValidator.ValidateNatsOptions(options, failures);
        if (failures.Count > 0)
            throw new InvalidOperationException(string.Join(" ", failures));

        var authOpts = NatsAuthOpts.Default;
        if (!string.IsNullOrWhiteSpace(options.NatsUsername) && !string.IsNullOrWhiteSpace(options.NatsPassword))
        {
            authOpts = authOpts with
            {
                Username = options.NatsUsername,
                Password = options.NatsPassword,
            };
        }
        else if (!string.IsNullOrWhiteSpace(options.NatsToken))
        {
            authOpts = authOpts with
            {
                Token = options.NatsToken,
            };
        }
        else if (!string.IsNullOrWhiteSpace(options.NatsCredsFile))
        {
            authOpts = authOpts with
            {
                CredsFile = options.NatsCredsFile,
            };
        }

        var tlsOpts = NatsTlsOpts.Default with
        {
            Mode = options.NatsTlsMode,
            InsecureSkipVerify = false,
            CaFile = string.IsNullOrWhiteSpace(options.NatsTlsCaFile) ? null : options.NatsTlsCaFile,
            CertFile = string.IsNullOrWhiteSpace(options.NatsTlsCertFile) ? null : options.NatsTlsCertFile,
            KeyFile = string.IsNullOrWhiteSpace(options.NatsTlsKeyFile) ? null : options.NatsTlsKeyFile,
        };

        return NatsOpts.Default with
        {
            Url = options.NatsUrl,
            Name = name,
            AuthOpts = authOpts,
            TlsOpts = tlsOpts,
        };
    }

    /// <summary>Connects to NATS. Failure throws, failing host startup fail-closed.</summary>
    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        await _connection.ConnectAsync().ConfigureAwait(false);
        _connected = true;
    }

    /// <inheritdoc />
    public async ValueTask PublishAsync(string subject, ReadOnlyMemory<byte> payload, string messageId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);
        ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
        if (!_connected)
            await ConnectAsync(cancellationToken).ConfigureAwait(false);
        var headers = new NatsHeaders();
        headers.Add("Nats-Msg-Id", messageId);
        PubAckResponse ack = await _jetStream.PublishAsync(
            subject,
            payload.ToArray(),
            serializer: _serializer,
            opts: null,
            headers: headers,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        ack.EnsureSuccess();
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _connection.DisposeAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }

    private sealed class RawBytesSerializer : INatsSerialize<byte[]>
    {
        public void Serialize(IBufferWriter<byte> writer, byte[] value) => writer.Write(value);
    }
}
