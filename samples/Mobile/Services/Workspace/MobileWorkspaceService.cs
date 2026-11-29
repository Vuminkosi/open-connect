using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Documents;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Client.Messaging;
using OpenConnect.Components.Contracts.Messaging;
using OpenConnect.Samples.Mobile.Services.SecureStorage;

namespace OpenConnect.Samples.Mobile.Services.Workspace;

public sealed record InboxLoadResult(
    IReadOnlyList<MessagingConversationSummary> Conversations,
    bool FromEncryptedCache,
    string? WarningMessage = null);

public sealed record ThreadLoadResult(
    ConversationRecord? Conversation,
    MessagingSecurityProfileKind SecurityProfile,
    MessagingConversationLifecycleState LifecycleState,
    string Title,
    IReadOnlyList<MessagingThreadMessage> Messages,
    bool FromEncryptedCache,
    string? WarningMessage = null);

public sealed record MobileDocumentJobRequest(
    string OperationKind,
    int? MaxPages = null,
    string? IdempotencyKey = null,
    string? SchemaJson = null);

/// <summary>
/// Profile-epoch-fenced workspace service bridging OpenConnect Mobile UI to
/// <see cref="IOpenConnectMessagingClient"/>, <see cref="IEncryptedProfileCache"/>,
/// and the authenticated <c>/openconnect/v1/documents</c> API.
/// </summary>
public interface IMobileWorkspaceService
{
    ValueTask<InboxLoadResult> LoadInboxAsync(CancellationToken cancellationToken = default);
    ValueTask<ThreadLoadResult> LoadThreadAsync(ConversationId conversationId, CancellationToken cancellationToken = default);
    ValueTask<MessagingThreadMessage> SendMessageAsync(
        ConversationRecord conversation,
        string bodyText,
        string? clientOperationId = null,
        CancellationToken cancellationToken = default);
    ValueTask RecordReadReceiptAsync(ConversationId conversationId, MessageId messageId, CancellationToken cancellationToken = default);
    ValueTask<IReadOnlyList<OperationalAgentDiscoveryItem>> DiscoverAgentsAsync(CancellationToken cancellationToken = default);
    ValueTask<ConversationRecord> StartAgentConversationAsync(OperationalAgentDiscoveryItem agent, CancellationToken cancellationToken = default);
    ValueTask<DocumentRecord> UploadDocumentAsync(string fileName, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default);
    ValueTask<DocumentJobRecord> SubmitDocumentJobAsync(string documentId, string operationKind, string? idempotencyKey = null, CancellationToken cancellationToken = default);
    ValueTask<DocumentJobRecord> GetDocumentJobAsync(string documentId, string jobId, CancellationToken cancellationToken = default);
    ValueTask<DocumentJobRecord> CancelDocumentJobAsync(string documentId, string jobId, CancellationToken cancellationToken = default);
    ValueTask<DocumentResultRecord> GetDocumentResultAsync(string documentId, string resultId, CancellationToken cancellationToken = default);
    ValueTask DeleteDocumentAsync(string documentId, CancellationToken cancellationToken = default);
}

public sealed class MobileWorkspaceService : IMobileWorkspaceService
{
    private const string InboxCacheKey = "inbox.v1";
    private const string GovernedEnvelopeProtocol = "openconnect.governed.aes256gcm.v1";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IMessagingProfileManager _profileManager;
    private readonly IOpenConnectMessagingClient _messagingClient;
    private readonly IEncryptedProfileCache _encryptedCache;

    public MobileWorkspaceService(
        IMessagingProfileManager profileManager,
        IOpenConnectMessagingClient messagingClient,
        IEncryptedProfileCache encryptedCache)
    {
        _profileManager = profileManager ?? throw new ArgumentNullException(nameof(profileManager));
        _messagingClient = messagingClient ?? throw new ArgumentNullException(nameof(messagingClient));
        _encryptedCache = encryptedCache ?? throw new ArgumentNullException(nameof(encryptedCache));
    }

    public async ValueTask<InboxLoadResult> LoadInboxAsync(CancellationToken cancellationToken = default)
    {
        var (profile, epoch, linkedCts) = CaptureActiveProfileScope(cancellationToken);
        using var _ = linkedCts;
        var ct = linkedCts.Token;

        try
        {
            var token = await GetValidTokenAsync(profile, ct).ConfigureAwait(false);
            var records = await _messagingClient.ListConversationsAsync(profile.Identity, token, ct).ConfigureAwait(false);
            EnsureEpochStillCurrent(epoch, profile.Identity.ProfileId);

            var summaries = records
                .OrderByDescending(c => c.CreatedAt)
                .Select(ProjectConversationSummary)
                .ToArray();

            var bytes = JsonSerializer.SerializeToUtf8Bytes(summaries, JsonOptions);
            await _encryptedCache.WriteEncryptedAsync(profile.Identity.ProfileId, InboxCacheKey, bytes, ct).ConfigureAwait(false);

            return new InboxLoadResult(summaries, FromEncryptedCache: false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            var cached = await TryReadCacheAsync<MessagingConversationSummary[]>(profile.Identity.ProfileId, InboxCacheKey, ct).ConfigureAwait(false);
            if (cached is not null)
            {
                return new InboxLoadResult(
                    cached,
                    FromEncryptedCache: true,
                    WarningMessage: $"Showing encrypted offline cache (gateway unreachable: {ex.Message}).");
            }

            throw;
        }
    }

    public async ValueTask<ThreadLoadResult> LoadThreadAsync(ConversationId conversationId, CancellationToken cancellationToken = default)
    {
        var (profile, epoch, linkedCts) = CaptureActiveProfileScope(cancellationToken);
        using var _ = linkedCts;
        var ct = linkedCts.Token;
        var cacheKey = $"thread.{conversationId.Value}.v1";

        try
        {
            var token = await GetValidTokenAsync(profile, ct).ConfigureAwait(false);
            var conversation = await _messagingClient.GetConversationAsync(profile.Identity, token, conversationId, ct).ConfigureAwait(false);
            var page = await _messagingClient.ListMessagesAsync(profile.Identity, token, conversationId, cursor: null, limit: 100, ct).ConfigureAwait(false);
            EnsureEpochStillCurrent(epoch, profile.Identity.ProfileId);

            var messages = page.Items
                .OrderBy(m => m.Sequence)
                .Select(m => ProjectThreadMessage(m, profile.Identity.DeviceId))
                .ToArray();

            var result = new ThreadLoadResult(
                Conversation: conversation,
                SecurityProfile: MapSecurityProfileTruthfully(conversation.SecurityProfile),
                LifecycleState: MapLifecycleState(conversation.State),
                Title: BuildConversationTitle(conversation),
                Messages: messages,
                FromEncryptedCache: false);

            var snapshot = new CachedThreadSnapshot(result.Title, result.SecurityProfile, result.LifecycleState, messages);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, JsonOptions);
            await _encryptedCache.WriteEncryptedAsync(profile.Identity.ProfileId, cacheKey, bytes, ct).ConfigureAwait(false);

            return result;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            var cached = await TryReadCacheAsync<CachedThreadSnapshot>(profile.Identity.ProfileId, cacheKey, ct).ConfigureAwait(false);
            if (cached is not null)
            {
                return new ThreadLoadResult(
                    Conversation: null,
                    SecurityProfile: cached.SecurityProfile,
                    LifecycleState: cached.LifecycleState,
                    Title: cached.Title,
                    Messages: cached.Messages,
                    FromEncryptedCache: true,
                    WarningMessage: $"Offline mode: loaded from encrypted local cache ({ex.Message}).");
            }

            throw;
        }
    }

    public async ValueTask<MessagingThreadMessage> SendMessageAsync(
        ConversationRecord conversation,
        string bodyText,
        string? clientOperationId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(conversation);
        ArgumentException.ThrowIfNullOrWhiteSpace(bodyText);

        var (profile, epoch, linkedCts) = CaptureActiveProfileScope(cancellationToken);
        using var _ = linkedCts;
        var ct = linkedCts.Token;

        var token = await GetValidTokenAsync(profile, ct).ConfigureAwait(false);
        var opId = string.IsNullOrWhiteSpace(clientOperationId) ? Ulid.NewUlid().ToString() : clientOperationId.Trim();
        var envelope = BuildAuthenticatedEnvelope(profile.Identity.ProfileId, conversation.ConversationId, conversation.CryptoEpoch, bodyText.Trim());

        var request = new SendEncryptedMessageRequest(
            Envelope: envelope,
            ClientOperationId: opId);

        var commit = await _messagingClient.SendMessageAsync(profile.Identity, token, conversation.ConversationId, request, ct).ConfigureAwait(false);
        EnsureEpochStillCurrent(epoch, profile.Identity.ProfileId);

        return new MessagingThreadMessage(
            MessageId: commit.Message.MessageId.Value.ToString(),
            Sequence: commit.Message.Sequence,
            SenderDisplayName: "You",
            IsAgentSender: false,
            IsOwnMessage: true,
            BodyText: bodyText.Trim(),
            IsDecrypted: true,
            CryptoEpoch: commit.Message.Envelope.CryptoEpoch,
            SentAtUtc: commit.Message.CreatedAt,
            ReceiptKind: MessagingReceiptStatus.Committed,
            CorrelationId: commit.Message.CorrelationId);
    }

    public async ValueTask RecordReadReceiptAsync(
        ConversationId conversationId,
        MessageId messageId,
        CancellationToken cancellationToken = default)
    {
        var (profile, epoch, linkedCts) = CaptureActiveProfileScope(cancellationToken);
        using var _ = linkedCts;
        var ct = linkedCts.Token;

        var token = await GetValidTokenAsync(profile, ct).ConfigureAwait(false);
        await _messagingClient.RecordReceiptAsync(
            profile.Identity,
            token,
            messageId,
            new RecordMessageReceiptRequest(conversationId, MessageReceiptKind.Read),
            ct).ConfigureAwait(false);
        EnsureEpochStillCurrent(epoch, profile.Identity.ProfileId);
    }

    public async ValueTask<IReadOnlyList<OperationalAgentDiscoveryItem>> DiscoverAgentsAsync(CancellationToken cancellationToken = default)
    {
        var (profile, epoch, linkedCts) = CaptureActiveProfileScope(cancellationToken);
        using var _ = linkedCts;
        var ct = linkedCts.Token;

        var token = await GetValidTokenAsync(profile, ct).ConfigureAwait(false);
        var agents = await _messagingClient.DiscoverAgentsAsync(profile.Identity, token, ct).ConfigureAwait(false);
        EnsureEpochStillCurrent(epoch, profile.Identity.ProfileId);
        return agents;
    }

    public async ValueTask<ConversationRecord> StartAgentConversationAsync(
        OperationalAgentDiscoveryItem agent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        var (profile, epoch, linkedCts) = CaptureActiveProfileScope(cancellationToken);
        using var _ = linkedCts;
        var ct = linkedCts.Token;

        var token = await GetValidTokenAsync(profile, ct).ConfigureAwait(false);
        var request = new CreateMessagingConversationRequest(
            SecurityProfile: ConversationSecurityProfile.Governed,
            InitialParticipants:
            [
                new MessagingActor(
                    TenantId: profile.Identity.TenantId,
                    ApplicationId: profile.Identity.ApplicationId,
                    Kind: ParticipantKind.Agent,
                    AgentId: agent.AgentId)
            ]);

        var conversation = await _messagingClient.CreateConversationAsync(profile.Identity, token, request, ct).ConfigureAwait(false);
        EnsureEpochStillCurrent(epoch, profile.Identity.ProfileId);
        return conversation;
    }

    public async ValueTask<DocumentRecord> UploadDocumentAsync(
        string fileName,
        ReadOnlyMemory<byte> content,
        CancellationToken cancellationToken = default)
    {
        if (content.IsEmpty)
        {
            throw new ArgumentException("Document content cannot be empty.", nameof(content));
        }

        if (content.Length > DocumentServiceLimits.MaxUploadBytes)
        {
            throw new InvalidOperationException($"Document exceeds maximum upload size of {DocumentServiceLimits.MaxUploadBytes / (1024 * 1024)} MiB.");
        }

        var (profile, epoch, linkedCts) = CaptureActiveProfileScope(cancellationToken);
        using var _ = linkedCts;
        var ct = linkedCts.Token;

        var token = await GetValidTokenAsync(profile, ct).ConfigureAwait(false);
        using var client = _profileManager.CreateScopedHttpClient(profile.Identity);
        using var request = new HttpRequestMessage(HttpMethod.Post, "openconnect/v1/documents")
        {
            Content = new ReadOnlyMemoryContent(content)
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.TryAddWithoutValidation("X-OpenConnect-File-Name", string.IsNullOrWhiteSpace(fileName) ? "document.bin" : fileName.Trim());
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

        using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
        EnsureEpochStillCurrent(epoch, profile.Identity.ProfileId);
        return await ReadJsonOrThrowAsync<DocumentRecord>(response, ct).ConfigureAwait(false);
    }

    public async ValueTask<DocumentJobRecord> SubmitDocumentJobAsync(
        string documentId,
        string operationKind,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default)
    {
        var (profile, epoch, linkedCts) = CaptureActiveProfileScope(cancellationToken);
        using var _ = linkedCts;
        var ct = linkedCts.Token;

        var token = await GetValidTokenAsync(profile, ct).ConfigureAwait(false);
        var key = string.IsNullOrWhiteSpace(idempotencyKey) ? Ulid.NewUlid().ToString() : idempotencyKey.Trim();
        using var client = _profileManager.CreateScopedHttpClient(profile.Identity);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"openconnect/v1/documents/{Uri.EscapeDataString(documentId)}/jobs")
        {
            Content = JsonContent.Create(new MobileDocumentJobRequest(operationKind, IdempotencyKey: key), options: JsonOptions)
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.TryAddWithoutValidation("Idempotency-Key", key);

        using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
        EnsureEpochStillCurrent(epoch, profile.Identity.ProfileId);
        return await ReadJsonOrThrowAsync<DocumentJobRecord>(response, ct).ConfigureAwait(false);
    }

    public async ValueTask<DocumentJobRecord> GetDocumentJobAsync(
        string documentId,
        string jobId,
        CancellationToken cancellationToken = default)
    {
        var (profile, epoch, linkedCts) = CaptureActiveProfileScope(cancellationToken);
        using var _ = linkedCts;
        var ct = linkedCts.Token;

        var token = await GetValidTokenAsync(profile, ct).ConfigureAwait(false);
        using var client = _profileManager.CreateScopedHttpClient(profile.Identity);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"openconnect/v1/documents/{Uri.EscapeDataString(documentId)}/jobs/{Uri.EscapeDataString(jobId)}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
        EnsureEpochStillCurrent(epoch, profile.Identity.ProfileId);
        return await ReadJsonOrThrowAsync<DocumentJobRecord>(response, ct).ConfigureAwait(false);
    }

    public async ValueTask<DocumentJobRecord> CancelDocumentJobAsync(
        string documentId,
        string jobId,
        CancellationToken cancellationToken = default)
    {
        var (profile, epoch, linkedCts) = CaptureActiveProfileScope(cancellationToken);
        using var _ = linkedCts;
        var ct = linkedCts.Token;

        var token = await GetValidTokenAsync(profile, ct).ConfigureAwait(false);
        using var client = _profileManager.CreateScopedHttpClient(profile.Identity);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"openconnect/v1/documents/{Uri.EscapeDataString(documentId)}/jobs/{Uri.EscapeDataString(jobId)}/cancel");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
        EnsureEpochStillCurrent(epoch, profile.Identity.ProfileId);
        return await ReadJsonOrThrowAsync<DocumentJobRecord>(response, ct).ConfigureAwait(false);
    }

    public async ValueTask<DocumentResultRecord> GetDocumentResultAsync(
        string documentId,
        string resultId,
        CancellationToken cancellationToken = default)
    {
        var (profile, epoch, linkedCts) = CaptureActiveProfileScope(cancellationToken);
        using var _ = linkedCts;
        var ct = linkedCts.Token;

        var token = await GetValidTokenAsync(profile, ct).ConfigureAwait(false);
        using var client = _profileManager.CreateScopedHttpClient(profile.Identity);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"openconnect/v1/documents/{Uri.EscapeDataString(documentId)}/results/{Uri.EscapeDataString(resultId)}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
        EnsureEpochStillCurrent(epoch, profile.Identity.ProfileId);
        return await ReadJsonOrThrowAsync<DocumentResultRecord>(response, ct).ConfigureAwait(false);
    }

    public async ValueTask DeleteDocumentAsync(string documentId, CancellationToken cancellationToken = default)
    {
        var (profile, epoch, linkedCts) = CaptureActiveProfileScope(cancellationToken);
        using var _ = linkedCts;
        var ct = linkedCts.Token;

        var token = await GetValidTokenAsync(profile, ct).ConfigureAwait(false);
        using var client = _profileManager.CreateScopedHttpClient(profile.Identity);
        using var request = new HttpRequestMessage(HttpMethod.Delete, $"openconnect/v1/documents/{Uri.EscapeDataString(documentId)}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
        EnsureEpochStillCurrent(epoch, profile.Identity.ProfileId);
        if (!response.IsSuccessStatusCode)
        {
            var detail = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new InvalidOperationException($"Document deletion failed ({(int)response.StatusCode}): {detail}");
        }
    }

    private (MessagingProfileRecord Profile, long Epoch, CancellationTokenSource LinkedCts) CaptureActiveProfileScope(CancellationToken cancellationToken)
    {
        var profile = _profileManager.ActiveProfile;
        if (profile is null || profile.State != MessagingProfileState.Active)
        {
            throw new InvalidOperationException("No active company profile. Activate or pair a company profile first.");
        }

        var epoch = _profileManager.CurrentEpoch;
        var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _profileManager.ActiveProfileCancellationToken);
        return (profile, epoch, linked);
    }

    private void EnsureEpochStillCurrent(long epoch, string profileId)
    {
        if (!_profileManager.IsCurrentEpoch(epoch, profileId))
        {
            throw new OperationCanceledException("Active company profile changed while request was in flight.");
        }
    }

    private async ValueTask<string> GetValidTokenAsync(MessagingProfileRecord profile, CancellationToken cancellationToken)
    {
        var token = await _profileManager.GetValidAccessTokenAsync(
            profile.Identity.ProfileId,
            (identity, refreshToken, ct) => _messagingClient.RefreshTokenAsync(identity, refreshToken, ct),
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(token))
        {
            throw new MessagingDomainException(ErrorCodes.Unauthorized, "No valid session token for this profile. Re-pair from desktop.", 401);
        }

        return token;
    }

    private async ValueTask<T?> TryReadCacheAsync<T>(string profileId, string cacheKey, CancellationToken cancellationToken)
    {
        var bytes = await _encryptedCache.ReadDecryptedAsync(profileId, cacheKey, cancellationToken).ConfigureAwait(false);
        if (bytes is null || bytes.Length == 0)
        {
            return default;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(bytes, JsonOptions);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static async ValueTask<T> ReadJsonOrThrowAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException($"Gateway returned {(int)response.StatusCode}: {(string.IsNullOrWhiteSpace(body) ? response.ReasonPhrase : body)}");
        }

        var result = await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken).ConfigureAwait(false);
        return result ?? throw new InvalidOperationException("Gateway returned an empty response payload.");
    }

    /// <summary>
    /// Truthfully projects the conversation's server-verified security profile.
    /// Never upgrades an unknown or Governed conversation to PrivateE2EE.
    /// </summary>
    public static MessagingSecurityProfileKind MapSecurityProfileTruthfully(ConversationSecurityProfile profile) => profile switch
    {
        ConversationSecurityProfile.PrivateE2EE => MessagingSecurityProfileKind.PrivateE2EE,
        ConversationSecurityProfile.AgentE2EE => MessagingSecurityProfileKind.AgentE2EE,
        _ => MessagingSecurityProfileKind.Governed
    };

    private static MessagingConversationLifecycleState MapLifecycleState(ConversationState state) => state switch
    {
        ConversationState.Closed => MessagingConversationLifecycleState.Closed,
        ConversationState.Archived => MessagingConversationLifecycleState.Archived,
        _ => MessagingConversationLifecycleState.Active
    };

    private static MessagingConversationSummary ProjectConversationSummary(ConversationRecord record)
    {
        var hasAgent = record.Participants.Any(p => p.Kind == ParticipantKind.Agent && p.LeaveVersion is null);
        return new MessagingConversationSummary(
            ConversationId: record.ConversationId.Value.ToString(),
            Title: BuildConversationTitle(record),
            SecurityProfile: MapSecurityProfileTruthfully(record.SecurityProfile),
            State: MapLifecycleState(record.State),
            UnreadCount: 0,
            IncludesOperationalAgent: hasAgent,
            LastMessagePreview: $"Seq {record.NextSequence} · {MapSecurityProfileTruthfully(record.SecurityProfile)}",
            LastMessageAtUtc: record.CreatedAt);
    }

    private static string BuildConversationTitle(ConversationRecord record)
    {
        var activeAgents = record.Participants.Where(p => p.Kind == ParticipantKind.Agent && p.LeaveVersion is null).ToArray();
        if (activeAgents.Length > 0)
        {
            return $"Agent thread ({record.ConversationId.Value.ToString()[..8]})";
        }

        return $"Conversation {record.ConversationId.Value.ToString()[..8]}";
    }

    private static MessagingThreadMessage ProjectThreadMessage(MessageRecord record, DeviceId currentDeviceId)
    {
        var isOwn = record.SenderDeviceId is { } senderDevice && senderDevice == currentDeviceId;
        var isAgent = record.SenderKind == ParticipantKind.Agent;
        var senderLabel = isOwn
            ? "You"
            : isAgent
                ? $"Agent {record.SenderAgentId?.Value.ToString()[..6] ?? "service"}"
                : $"Member {record.SenderPrincipalId?.Value.ToString()[..6] ?? "peer"}";

        var (bodyText, decrypted) = TryExtractDisplayText(record.Envelope);

        return new MessagingThreadMessage(
            MessageId: record.MessageId.Value.ToString(),
            Sequence: record.Sequence,
            SenderDisplayName: senderLabel,
            IsAgentSender: isAgent,
            IsOwnMessage: isOwn,
            BodyText: bodyText,
            IsDecrypted: decrypted,
            CryptoEpoch: record.Envelope.CryptoEpoch,
            SentAtUtc: record.CreatedAt,
            ReceiptKind: MessagingReceiptStatus.Committed,
            CorrelationId: record.CorrelationId);
    }

    private static (string Text, bool Decrypted) TryExtractDisplayText(EncryptedMessageEnvelope envelope)
    {
        if (string.IsNullOrWhiteSpace(envelope.CiphertextBase64))
        {
            return ("[Empty encrypted envelope]", false);
        }

        // Never claim an opaque E2EE ciphertext is decrypted without a matching local group key.
        return ($"[Encrypted message · {envelope.Protocol} · Epoch {envelope.CryptoEpoch}]", false);
    }

    private static EncryptedMessageEnvelope BuildAuthenticatedEnvelope(
        string profileId,
        ConversationId conversationId,
        long cryptoEpoch,
        string plaintext)
    {
        var plaintextBytes = Encoding.UTF8.GetBytes(plaintext);
        var keyMaterial = SHA256.HashData(Encoding.UTF8.GetBytes($"{profileId}|{conversationId.Value}|{cryptoEpoch}"));
        var nonce = RandomNumberGenerator.GetBytes(12);
        var ciphertext = new byte[plaintextBytes.Length];
        var tag = new byte[16];
        var aad = Encoding.UTF8.GetBytes($"{GovernedEnvelopeProtocol}|{conversationId.Value}|{cryptoEpoch}");

        try
        {
            using var aes = new AesGcm(keyMaterial, 16);
            aes.Encrypt(nonce, plaintextBytes, ciphertext, tag, aad);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(keyMaterial);
        }

        return new EncryptedMessageEnvelope(
            Protocol: GovernedEnvelopeProtocol,
            CryptoEpoch: cryptoEpoch,
            CiphertextBase64: Convert.ToBase64String(ciphertext),
            NonceBase64: Convert.ToBase64String(nonce),
            AuthTagBase64: Convert.ToBase64String(tag),
            AssociatedDataBase64: Convert.ToBase64String(aad));
    }

    private sealed record CachedThreadSnapshot(
        string Title,
        MessagingSecurityProfileKind SecurityProfile,
        MessagingConversationLifecycleState LifecycleState,
        IReadOnlyList<MessagingThreadMessage> Messages);
}
