using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenConnect.Docs.AssistantHost.Migrations.Application
{
    /// <inheritdoc />
    public partial class InitialApplication : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "openconnect");

            migrationBuilder.CreateTable(
                name: "ApprovalNonces",
                schema: "openconnect",
                columns: table => new
                {
                    TenantId = table.Column<string>(type: "character varying(26)", unicode: false, maxLength: 26, nullable: false),
                    Nonce = table.Column<string>(type: "character varying(64)", unicode: false, maxLength: 64, nullable: false),
                    ApprovalId = table.Column<Guid>(type: "uuid", nullable: false),
                    RequestId = table.Column<string>(type: "character varying(256)", unicode: false, maxLength: 256, nullable: false),
                    PrincipalId = table.Column<string>(type: "character varying(26)", unicode: false, maxLength: 26, nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ApprovalNonces", x => new { x.TenantId, x.Nonce });
                });

            migrationBuilder.CreateTable(
                name: "Approvals",
                schema: "openconnect",
                columns: table => new
                {
                    ApprovalId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantScope = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    PrincipalScope = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    TaskId = table.Column<Guid>(type: "uuid", nullable: false),
                    CommandId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    CommandDigest = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    ConsumedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    State = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Decision = table.Column<string>(type: "text", nullable: true),
                    BoundArgumentsHash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    CreatedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ExpiresUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    DecidedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Approvals", x => x.ApprovalId);
                });

            migrationBuilder.CreateTable(
                name: "Events",
                schema: "openconnect",
                columns: table => new
                {
                    EventId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantScope = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    SessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Sequence = table.Column<long>(type: "bigint", nullable: false),
                    EventType = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    SanitizedPayload = table.Column<string>(type: "text", nullable: false),
                    OccurredUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CorrelationId = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Events", x => x.EventId);
                });

            migrationBuilder.CreateTable(
                name: "Leases",
                schema: "openconnect",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantScope = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ResourceKey = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    Owner = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    FencingVersion = table.Column<long>(type: "bigint", nullable: false),
                    ExpiresUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Leases", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "MessagingConversations",
                schema: "openconnect",
                columns: table => new
                {
                    TenantId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ApplicationId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ConversationId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    SecurityProfile = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    State = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    MembershipVersion = table.Column<long>(type: "bigint", nullable: false),
                    CryptoEpoch = table.Column<long>(type: "bigint", nullable: false),
                    NextSequence = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MessagingConversations", x => new { x.TenantId, x.ApplicationId, x.ConversationId });
                });

            migrationBuilder.CreateTable(
                name: "MessagingDevices",
                schema: "openconnect",
                columns: table => new
                {
                    TenantId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ApplicationId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    DeviceId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    PrincipalId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Platform = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    DisplayName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    PublicKeyBase64 = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false),
                    KeyFingerprint = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastSeenAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    RevokedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MessagingDevices", x => new { x.TenantId, x.ApplicationId, x.DeviceId });
                });

            migrationBuilder.CreateTable(
                name: "MessagingEnrollments",
                schema: "openconnect",
                columns: table => new
                {
                    TenantId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ApplicationId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    EnrollmentId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    InitiatingPrincipalId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Issuer = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    Subject = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    TokenHashSha256 = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    VerificationCode = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    State = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ExpiresAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ClaimedDeviceId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ClaimedDevicePublicKeyBase64 = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                    ClaimedDeviceName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    ClaimedPlatform = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    ChallengeNonceBase64 = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    ClaimedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ApprovedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ConsumedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Version = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MessagingEnrollments", x => new { x.TenantId, x.ApplicationId, x.EnrollmentId });
                });

            migrationBuilder.CreateTable(
                name: "MessagingKeyPackages",
                schema: "openconnect",
                columns: table => new
                {
                    TenantId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ApplicationId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    KeyPackageId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    OwnerPrincipalId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    OwnerAgentId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    DeviceId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Protocol = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    PublicPackageBase64 = table.Column<string>(type: "text", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ExpiresAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Consumed = table.Column<bool>(type: "boolean", nullable: false),
                    ConsumedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MessagingKeyPackages", x => new { x.TenantId, x.ApplicationId, x.KeyPackageId });
                });

            migrationBuilder.CreateTable(
                name: "MessagingPushRegistrations",
                schema: "openconnect",
                columns: table => new
                {
                    TenantId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ApplicationId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    RegistrationId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    PrincipalId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    DeviceId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Provider = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ProtectedTokenHandle = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                    ConsentGranted = table.Column<bool>(type: "boolean", nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MessagingPushRegistrations", x => new { x.TenantId, x.ApplicationId, x.RegistrationId });
                });

            migrationBuilder.CreateTable(
                name: "MessagingRefreshGrants",
                schema: "openconnect",
                columns: table => new
                {
                    TenantId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ApplicationId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    GrantId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    FamilyId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    DeviceId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    PrincipalId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Issuer = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    Subject = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    Audience = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    TokenHashSha256 = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    IssuedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ExpiresAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    RotatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RevokedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Version = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MessagingRefreshGrants", x => new { x.TenantId, x.ApplicationId, x.GrantId });
                });

            migrationBuilder.CreateTable(
                name: "NativeAgentSessions",
                schema: "openconnect",
                columns: table => new
                {
                    BindingKey = table.Column<string>(type: "character varying(64)", unicode: false, maxLength: 64, nullable: false),
                    SessionId = table.Column<string>(type: "character varying(26)", unicode: false, maxLength: 26, nullable: false),
                    TenantId = table.Column<string>(type: "character varying(26)", unicode: false, maxLength: 26, nullable: false),
                    PrincipalId = table.Column<string>(type: "character varying(26)", unicode: false, maxLength: 26, nullable: false),
                    AgentId = table.Column<string>(type: "text", nullable: false),
                    DefinitionRevision = table.Column<string>(type: "text", nullable: false),
                    MafVersion = table.Column<string>(type: "text", nullable: false),
                    SchemaVersion = table.Column<string>(type: "text", nullable: false),
                    ProviderId = table.Column<string>(type: "text", nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false),
                    Ciphertext = table.Column<byte[]>(type: "bytea", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NativeAgentSessions", x => x.BindingKey);
                });

            migrationBuilder.CreateTable(
                name: "OperationalRuns",
                schema: "openconnect",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantScope = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    WorkloadScope = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    RunId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    FencingVersion = table.Column<long>(type: "bigint", nullable: false),
                    CreatedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ExpiresUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OperationalRuns", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Outbox",
                schema: "openconnect",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantScope = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    EventId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    Subject = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    SanitizedPayload = table.Column<string>(type: "text", nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    FencingVersion = table.Column<long>(type: "bigint", nullable: false),
                    LeaseOwner = table.Column<string>(type: "text", nullable: true),
                    LeaseExpiresUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CreatedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    PublishedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    NextAttemptUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Attempts = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Outbox", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PrivacyTokens",
                schema: "openconnect",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantScope = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    PrincipalOrWorkloadScope = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    SessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    TurnId = table.Column<Guid>(type: "uuid", nullable: true),
                    TokenId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    EntityType = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    EncryptedValue = table.Column<byte[]>(type: "bytea", nullable: false),
                    Nonce = table.Column<byte[]>(type: "bytea", nullable: false),
                    AuthenticationTag = table.Column<byte[]>(type: "bytea", nullable: false),
                    WrappedDataKey = table.Column<byte[]>(type: "bytea", nullable: false),
                    KeyProviderId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    KeyVersion = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    BindingDigest = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    CreatedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ExpiresUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PrivacyTokens", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PublicSessionMappings",
                schema: "openconnect",
                columns: table => new
                {
                    PublicId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<string>(type: "character varying(26)", unicode: false, maxLength: 26, nullable: false),
                    InternalSessionId = table.Column<string>(type: "character varying(26)", unicode: false, maxLength: 26, nullable: false),
                    PrincipalId = table.Column<string>(type: "character varying(26)", unicode: false, maxLength: 26, nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PublicSessionMappings", x => new { x.TenantId, x.PublicId });
                });

            migrationBuilder.CreateTable(
                name: "Sessions",
                schema: "openconnect",
                columns: table => new
                {
                    SessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantScope = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    PrincipalScope = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false),
                    ContextCheckpoint = table.Column<string>(type: "text", nullable: true),
                    CreatedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ExpiresUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Sessions", x => x.SessionId);
                });

            migrationBuilder.CreateTable(
                name: "Tasks",
                schema: "openconnect",
                columns: table => new
                {
                    TaskId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantScope = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    PrincipalScope = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    SessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    ClientTaskId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    WorkloadScope = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    AgentId = table.Column<string>(type: "text", nullable: false),
                    State = table.Column<string>(type: "text", nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false),
                    CanonicalHash = table.Column<string>(type: "text", nullable: false),
                    InputRef = table.Column<string>(type: "text", nullable: true),
                    ResultRef = table.Column<string>(type: "text", nullable: true),
                    ReceiptPayload = table.Column<string>(type: "text", nullable: true),
                    ReceiptStatus = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    CreatedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CompletedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Tasks", x => x.TaskId);
                });

            migrationBuilder.CreateTable(
                name: "Turns",
                schema: "openconnect",
                columns: table => new
                {
                    TurnId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantScope = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    PrincipalScope = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    SessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Sequence = table.Column<long>(type: "bigint", nullable: false),
                    State = table.Column<string>(type: "text", nullable: false),
                    Context = table.Column<string>(type: "text", nullable: true),
                    StartedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CompletedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Turns", x => x.TurnId);
                });

            migrationBuilder.CreateTable(
                name: "MessagingAttachments",
                schema: "openconnect",
                columns: table => new
                {
                    TenantId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ApplicationId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    AttachmentId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ConversationId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ObjectKey = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    ObjectVersion = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    EncryptedSizeBytes = table.Column<long>(type: "bigint", nullable: false),
                    EncryptedDigestSha256 = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    State = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ExpiresAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MessagingAttachments", x => new { x.TenantId, x.ApplicationId, x.AttachmentId });
                    table.ForeignKey(
                        name: "FK_MessagingAttachments_MessagingConversations_TenantId_Applic~",
                        columns: x => new { x.TenantId, x.ApplicationId, x.ConversationId },
                        principalSchema: "openconnect",
                        principalTable: "MessagingConversations",
                        principalColumns: new[] { "TenantId", "ApplicationId", "ConversationId" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "MessagingCalls",
                schema: "openconnect",
                columns: table => new
                {
                    TenantId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ApplicationId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    CallId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ConversationId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    CallerKind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    CallerPrincipalId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    CallerAgentId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    AllowedHumanRecipientsJson = table.Column<string>(type: "text", nullable: false),
                    State = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    MediaSecurityMode = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ExpiresAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    AcceptedDeviceId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    AcceptedPrincipalId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    VoiceSessionId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    AdmissionTokenHash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    EndedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    EndReason = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    Version = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MessagingCalls", x => new { x.TenantId, x.ApplicationId, x.CallId });
                    table.ForeignKey(
                        name: "FK_MessagingCalls_MessagingConversations_TenantId_ApplicationI~",
                        columns: x => new { x.TenantId, x.ApplicationId, x.ConversationId },
                        principalSchema: "openconnect",
                        principalTable: "MessagingConversations",
                        principalColumns: new[] { "TenantId", "ApplicationId", "ConversationId" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "MessagingContinuations",
                schema: "openconnect",
                columns: table => new
                {
                    TenantId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ApplicationId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ContinuationId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ConversationId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    TriggeringEventId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    AgentId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    RecipientPrincipalId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    TaskId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    SessionId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ExecutionIdempotencyKey = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    LeaseOwner = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    LeaseFence = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MessagingContinuations", x => new { x.TenantId, x.ApplicationId, x.ContinuationId });
                    table.ForeignKey(
                        name: "FK_MessagingContinuations_MessagingConversations_TenantId_Appl~",
                        columns: x => new { x.TenantId, x.ApplicationId, x.ConversationId },
                        principalSchema: "openconnect",
                        principalTable: "MessagingConversations",
                        principalColumns: new[] { "TenantId", "ApplicationId", "ConversationId" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "MessagingFollowUps",
                schema: "openconnect",
                columns: table => new
                {
                    TenantId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ApplicationId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    FollowUpId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ConversationId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    TaskId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    AgentId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    RecipientPrincipalId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    DueAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Attempt = table.Column<int>(type: "integer", nullable: false),
                    MaxAttempts = table.Column<int>(type: "integer", nullable: false),
                    State = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    IdempotencyKey = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    CausalEventId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    LeaseOwner = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    LeaseFence = table.Column<long>(type: "bigint", nullable: false),
                    LeaseExpiresAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    QuietHoursStartUtc = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    QuietHoursEndUtc = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    TimeZoneId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    LastDispatchedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CompletedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MessagingFollowUps", x => new { x.TenantId, x.ApplicationId, x.FollowUpId });
                    table.ForeignKey(
                        name: "FK_MessagingFollowUps_MessagingConversations_TenantId_Applicat~",
                        columns: x => new { x.TenantId, x.ApplicationId, x.ConversationId },
                        principalSchema: "openconnect",
                        principalTable: "MessagingConversations",
                        principalColumns: new[] { "TenantId", "ApplicationId", "ConversationId" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "MessagingMessages",
                schema: "openconnect",
                columns: table => new
                {
                    TenantId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ApplicationId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ConversationId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    MessageId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Sequence = table.Column<long>(type: "bigint", nullable: false),
                    SenderKind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    SenderPrincipalId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    SenderAgentId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    SenderDeviceId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    SenderKey = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    Protocol = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    CryptoEpoch = table.Column<long>(type: "bigint", nullable: false),
                    CiphertextBase64 = table.Column<string>(type: "text", nullable: false),
                    NonceBase64 = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    AuthTagBase64 = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    AssociatedDataBase64 = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                    SenderKeyId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    ClientOperationId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    PayloadDigestSha256 = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    CorrelationId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MessagingMessages", x => new { x.TenantId, x.ApplicationId, x.ConversationId, x.MessageId });
                    table.ForeignKey(
                        name: "FK_MessagingMessages_MessagingConversations_TenantId_Applicati~",
                        columns: x => new { x.TenantId, x.ApplicationId, x.ConversationId },
                        principalSchema: "openconnect",
                        principalTable: "MessagingConversations",
                        principalColumns: new[] { "TenantId", "ApplicationId", "ConversationId" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "MessagingParticipants",
                schema: "openconnect",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ApplicationId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ConversationId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    PrincipalId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    AgentId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    ParticipantKey = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    Role = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    JoinVersion = table.Column<long>(type: "bigint", nullable: false),
                    LeaveVersion = table.Column<long>(type: "bigint", nullable: true),
                    JoinedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MessagingParticipants", x => x.Id);
                    table.ForeignKey(
                        name: "FK_MessagingParticipants_MessagingConversations_TenantId_Appli~",
                        columns: x => new { x.TenantId, x.ApplicationId, x.ConversationId },
                        principalSchema: "openconnect",
                        principalTable: "MessagingConversations",
                        principalColumns: new[] { "TenantId", "ApplicationId", "ConversationId" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "MessagingReceipts",
                schema: "openconnect",
                columns: table => new
                {
                    TenantId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ApplicationId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    MessageId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    DeviceId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ConversationId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    PrincipalId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Rank = table.Column<int>(type: "integer", nullable: false),
                    Sequence = table.Column<long>(type: "bigint", nullable: false),
                    RecordedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    DeliveredAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ReadAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    FailureReason = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MessagingReceipts", x => new { x.TenantId, x.ApplicationId, x.MessageId, x.DeviceId });
                    table.ForeignKey(
                        name: "FK_MessagingReceipts_MessagingMessages_TenantId_ApplicationId_~",
                        columns: x => new { x.TenantId, x.ApplicationId, x.ConversationId, x.MessageId },
                        principalSchema: "openconnect",
                        principalTable: "MessagingMessages",
                        principalColumns: new[] { "TenantId", "ApplicationId", "ConversationId", "MessageId" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ApprovalNonces_ApprovalId",
                schema: "openconnect",
                table: "ApprovalNonces",
                column: "ApprovalId");

            migrationBuilder.CreateIndex(
                name: "IX_ApprovalNonces_RequestId",
                schema: "openconnect",
                table: "ApprovalNonces",
                column: "RequestId");

            migrationBuilder.CreateIndex(
                name: "IX_Approvals_TenantScope_PrincipalScope_TaskId_CommandId",
                schema: "openconnect",
                table: "Approvals",
                columns: new[] { "TenantScope", "PrincipalScope", "TaskId", "CommandId" });

            migrationBuilder.CreateIndex(
                name: "IX_Approvals_TenantScope_TaskId",
                schema: "openconnect",
                table: "Approvals",
                columns: new[] { "TenantScope", "TaskId" });

            migrationBuilder.CreateIndex(
                name: "IX_Events_TenantScope_SessionId_Sequence",
                schema: "openconnect",
                table: "Events",
                columns: new[] { "TenantScope", "SessionId", "Sequence" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Leases_TenantScope_ResourceKey",
                schema: "openconnect",
                table: "Leases",
                columns: new[] { "TenantScope", "ResourceKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_MessagingAttachments_TenantId_ApplicationId_ConversationId_~",
                schema: "openconnect",
                table: "MessagingAttachments",
                columns: new[] { "TenantId", "ApplicationId", "ConversationId", "State" });

            migrationBuilder.CreateIndex(
                name: "IX_MessagingAttachments_TenantId_ApplicationId_ObjectKey_Objec~",
                schema: "openconnect",
                table: "MessagingAttachments",
                columns: new[] { "TenantId", "ApplicationId", "ObjectKey", "ObjectVersion" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_MessagingCalls_TenantId_ApplicationId_ConversationId_State",
                schema: "openconnect",
                table: "MessagingCalls",
                columns: new[] { "TenantId", "ApplicationId", "ConversationId", "State" });

            migrationBuilder.CreateIndex(
                name: "IX_MessagingCalls_TenantId_CallId",
                schema: "openconnect",
                table: "MessagingCalls",
                columns: new[] { "TenantId", "CallId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_MessagingContinuations_TenantId_ApplicationId_ConversationI~",
                schema: "openconnect",
                table: "MessagingContinuations",
                columns: new[] { "TenantId", "ApplicationId", "ConversationId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_MessagingContinuations_TenantId_ApplicationId_ExecutionIdem~",
                schema: "openconnect",
                table: "MessagingContinuations",
                columns: new[] { "TenantId", "ApplicationId", "ExecutionIdempotencyKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_MessagingConversations_TenantId_ApplicationId_State",
                schema: "openconnect",
                table: "MessagingConversations",
                columns: new[] { "TenantId", "ApplicationId", "State" });

            migrationBuilder.CreateIndex(
                name: "IX_MessagingConversations_TenantId_ConversationId",
                schema: "openconnect",
                table: "MessagingConversations",
                columns: new[] { "TenantId", "ConversationId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_MessagingDevices_TenantId_ApplicationId_PrincipalId_Status",
                schema: "openconnect",
                table: "MessagingDevices",
                columns: new[] { "TenantId", "ApplicationId", "PrincipalId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_MessagingDevices_TenantId_DeviceId",
                schema: "openconnect",
                table: "MessagingDevices",
                columns: new[] { "TenantId", "DeviceId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_MessagingEnrollments_TenantId_ApplicationId_InitiatingPrinc~",
                schema: "openconnect",
                table: "MessagingEnrollments",
                columns: new[] { "TenantId", "ApplicationId", "InitiatingPrincipalId", "State" });

            migrationBuilder.CreateIndex(
                name: "IX_MessagingEnrollments_TenantId_EnrollmentId",
                schema: "openconnect",
                table: "MessagingEnrollments",
                columns: new[] { "TenantId", "EnrollmentId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_MessagingEnrollments_TokenHashSha256",
                schema: "openconnect",
                table: "MessagingEnrollments",
                column: "TokenHashSha256",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_MessagingFollowUps_State_DueAtUtc_LeaseExpiresAtUtc",
                schema: "openconnect",
                table: "MessagingFollowUps",
                columns: new[] { "State", "DueAtUtc", "LeaseExpiresAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_MessagingFollowUps_TenantId_ApplicationId_ConversationId_Re~",
                schema: "openconnect",
                table: "MessagingFollowUps",
                columns: new[] { "TenantId", "ApplicationId", "ConversationId", "RecipientPrincipalId", "State" });

            migrationBuilder.CreateIndex(
                name: "IX_MessagingFollowUps_TenantId_ApplicationId_IdempotencyKey",
                schema: "openconnect",
                table: "MessagingFollowUps",
                columns: new[] { "TenantId", "ApplicationId", "IdempotencyKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_MessagingFollowUps_TenantId_FollowUpId",
                schema: "openconnect",
                table: "MessagingFollowUps",
                columns: new[] { "TenantId", "FollowUpId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_MessagingKeyPackages_TenantId_ApplicationId_DeviceId_Consum~",
                schema: "openconnect",
                table: "MessagingKeyPackages",
                columns: new[] { "TenantId", "ApplicationId", "DeviceId", "Consumed", "ExpiresAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_MessagingMessages_TenantId_ApplicationId_ConversationId_Sen~",
                schema: "openconnect",
                table: "MessagingMessages",
                columns: new[] { "TenantId", "ApplicationId", "ConversationId", "SenderKey", "ClientOperationId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_MessagingMessages_TenantId_ApplicationId_ConversationId_Seq~",
                schema: "openconnect",
                table: "MessagingMessages",
                columns: new[] { "TenantId", "ApplicationId", "ConversationId", "Sequence" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_MessagingMessages_TenantId_ConversationId_ClientOperationId",
                schema: "openconnect",
                table: "MessagingMessages",
                columns: new[] { "TenantId", "ConversationId", "ClientOperationId" });

            migrationBuilder.CreateIndex(
                name: "IX_MessagingMessages_TenantId_ConversationId_MessageId",
                schema: "openconnect",
                table: "MessagingMessages",
                columns: new[] { "TenantId", "ConversationId", "MessageId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_MessagingParticipants_TenantId_ApplicationId_AgentId_Status",
                schema: "openconnect",
                table: "MessagingParticipants",
                columns: new[] { "TenantId", "ApplicationId", "AgentId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_MessagingParticipants_TenantId_ApplicationId_ConversationId~",
                schema: "openconnect",
                table: "MessagingParticipants",
                columns: new[] { "TenantId", "ApplicationId", "ConversationId", "ParticipantKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_MessagingParticipants_TenantId_ApplicationId_PrincipalId_St~",
                schema: "openconnect",
                table: "MessagingParticipants",
                columns: new[] { "TenantId", "ApplicationId", "PrincipalId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_MessagingPushRegistrations_TenantId_ApplicationId_DeviceId_~",
                schema: "openconnect",
                table: "MessagingPushRegistrations",
                columns: new[] { "TenantId", "ApplicationId", "DeviceId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_MessagingPushRegistrations_TenantId_ApplicationId_Principal~",
                schema: "openconnect",
                table: "MessagingPushRegistrations",
                columns: new[] { "TenantId", "ApplicationId", "PrincipalId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_MessagingReceipts_TenantId_ApplicationId_ConversationId_Mes~",
                schema: "openconnect",
                table: "MessagingReceipts",
                columns: new[] { "TenantId", "ApplicationId", "ConversationId", "MessageId" });

            migrationBuilder.CreateIndex(
                name: "IX_MessagingReceipts_TenantId_ApplicationId_ConversationId_Pri~",
                schema: "openconnect",
                table: "MessagingReceipts",
                columns: new[] { "TenantId", "ApplicationId", "ConversationId", "PrincipalId" });

            migrationBuilder.CreateIndex(
                name: "IX_MessagingReceipts_TenantId_MessageId_DeviceId",
                schema: "openconnect",
                table: "MessagingReceipts",
                columns: new[] { "TenantId", "MessageId", "DeviceId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_MessagingRefreshGrants_TenantId_ApplicationId_DeviceId_Stat~",
                schema: "openconnect",
                table: "MessagingRefreshGrants",
                columns: new[] { "TenantId", "ApplicationId", "DeviceId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_MessagingRefreshGrants_TenantId_ApplicationId_FamilyId_Stat~",
                schema: "openconnect",
                table: "MessagingRefreshGrants",
                columns: new[] { "TenantId", "ApplicationId", "FamilyId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_MessagingRefreshGrants_TokenHashSha256",
                schema: "openconnect",
                table: "MessagingRefreshGrants",
                column: "TokenHashSha256",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_OperationalRuns_TenantScope_WorkloadScope_RunId",
                schema: "openconnect",
                table: "OperationalRuns",
                columns: new[] { "TenantScope", "WorkloadScope", "RunId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Outbox_Status_NextAttemptUtc",
                schema: "openconnect",
                table: "Outbox",
                columns: new[] { "Status", "NextAttemptUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_Outbox_TenantScope_EventId",
                schema: "openconnect",
                table: "Outbox",
                columns: new[] { "TenantScope", "EventId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PrivacyTokens_ExpiresUtc",
                schema: "openconnect",
                table: "PrivacyTokens",
                column: "ExpiresUtc");

            migrationBuilder.CreateIndex(
                name: "IX_PrivacyTokens_TenantScope_PrincipalOrWorkloadScope_TokenId_~",
                schema: "openconnect",
                table: "PrivacyTokens",
                columns: new[] { "TenantScope", "PrincipalOrWorkloadScope", "TokenId", "SessionId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PublicSessionMappings_InternalSessionId",
                schema: "openconnect",
                table: "PublicSessionMappings",
                column: "InternalSessionId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Sessions_TenantScope_PrincipalScope",
                schema: "openconnect",
                table: "Sessions",
                columns: new[] { "TenantScope", "PrincipalScope" });

            migrationBuilder.CreateIndex(
                name: "IX_Tasks_SessionId",
                schema: "openconnect",
                table: "Tasks",
                column: "SessionId");

            migrationBuilder.CreateIndex(
                name: "IX_Tasks_TenantScope_PrincipalScope_ClientTaskId",
                schema: "openconnect",
                table: "Tasks",
                columns: new[] { "TenantScope", "PrincipalScope", "ClientTaskId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Turns_SessionId_Sequence",
                schema: "openconnect",
                table: "Turns",
                columns: new[] { "SessionId", "Sequence" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ApprovalNonces",
                schema: "openconnect");

            migrationBuilder.DropTable(
                name: "Approvals",
                schema: "openconnect");

            migrationBuilder.DropTable(
                name: "Events",
                schema: "openconnect");

            migrationBuilder.DropTable(
                name: "Leases",
                schema: "openconnect");

            migrationBuilder.DropTable(
                name: "MessagingAttachments",
                schema: "openconnect");

            migrationBuilder.DropTable(
                name: "MessagingCalls",
                schema: "openconnect");

            migrationBuilder.DropTable(
                name: "MessagingContinuations",
                schema: "openconnect");

            migrationBuilder.DropTable(
                name: "MessagingDevices",
                schema: "openconnect");

            migrationBuilder.DropTable(
                name: "MessagingEnrollments",
                schema: "openconnect");

            migrationBuilder.DropTable(
                name: "MessagingFollowUps",
                schema: "openconnect");

            migrationBuilder.DropTable(
                name: "MessagingKeyPackages",
                schema: "openconnect");

            migrationBuilder.DropTable(
                name: "MessagingParticipants",
                schema: "openconnect");

            migrationBuilder.DropTable(
                name: "MessagingPushRegistrations",
                schema: "openconnect");

            migrationBuilder.DropTable(
                name: "MessagingReceipts",
                schema: "openconnect");

            migrationBuilder.DropTable(
                name: "MessagingRefreshGrants",
                schema: "openconnect");

            migrationBuilder.DropTable(
                name: "NativeAgentSessions",
                schema: "openconnect");

            migrationBuilder.DropTable(
                name: "OperationalRuns",
                schema: "openconnect");

            migrationBuilder.DropTable(
                name: "Outbox",
                schema: "openconnect");

            migrationBuilder.DropTable(
                name: "PrivacyTokens",
                schema: "openconnect");

            migrationBuilder.DropTable(
                name: "PublicSessionMappings",
                schema: "openconnect");

            migrationBuilder.DropTable(
                name: "Sessions",
                schema: "openconnect");

            migrationBuilder.DropTable(
                name: "Tasks",
                schema: "openconnect");

            migrationBuilder.DropTable(
                name: "Turns",
                schema: "openconnect");

            migrationBuilder.DropTable(
                name: "MessagingMessages",
                schema: "openconnect");

            migrationBuilder.DropTable(
                name: "MessagingConversations",
                schema: "openconnect");
        }
    }
}
