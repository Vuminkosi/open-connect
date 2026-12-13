using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenConnect.Docs.AssistantHost.Migrations.Application
{
    /// <inheritdoc />
    public partial class AddMessagingReplayJournal : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "NextEventSequence",
                schema: "openconnect",
                table: "MessagingConversations",
                type: "bigint",
                nullable: false,
                defaultValue: 1L);

            migrationBuilder.CreateTable(
                name: "MessagingReplayEvents",
                schema: "openconnect",
                columns: table => new
                {
                    TenantId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ApplicationId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ConversationId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Sequence = table.Column<long>(type: "bigint", nullable: false),
                    EventId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Type = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    PayloadJson = table.Column<string>(type: "text", nullable: false),
                    OccurredAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CorrelationId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MessagingReplayEvents", x => new { x.TenantId, x.ApplicationId, x.ConversationId, x.Sequence });
                    table.ForeignKey(
                        name: "FK_MessagingReplayEvents_MessagingConversations_TenantId_Appli~",
                        columns: x => new { x.TenantId, x.ApplicationId, x.ConversationId },
                        principalSchema: "openconnect",
                        principalTable: "MessagingConversations",
                        principalColumns: new[] { "TenantId", "ApplicationId", "ConversationId" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_MessagingReplayEvents_TenantId_ApplicationId_EventId",
                schema: "openconnect",
                table: "MessagingReplayEvents",
                columns: new[] { "TenantId", "ApplicationId", "EventId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            throw new NotSupportedException("Downgrading the messaging replay journal would delete persisted events.");
        }
    }
}
