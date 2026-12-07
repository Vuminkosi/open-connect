using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenConnect.Samples.Blazor.Migrations
{
    /// <inheritdoc />
    public partial class AddMessagingReplayJournal : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "NextEventSequence",
                table: "oc_messagingconversations",
                type: "INTEGER",
                nullable: false,
                defaultValue: 1L);

            migrationBuilder.CreateTable(
                name: "oc_messagingreplayevents",
                columns: table => new
                {
                    TenantId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    ApplicationId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    ConversationId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Sequence = table.Column<long>(type: "INTEGER", nullable: false),
                    EventId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    Type = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    PayloadJson = table.Column<string>(type: "TEXT", nullable: false),
                    OccurredAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    CorrelationId = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oc_messagingreplayevents", x => new { x.TenantId, x.ApplicationId, x.ConversationId, x.Sequence });
                    table.ForeignKey(
                        name: "FK_oc_messagingreplayevents_oc_messagingconversations_TenantId_ApplicationId_ConversationId",
                        columns: x => new { x.TenantId, x.ApplicationId, x.ConversationId },
                        principalTable: "oc_messagingconversations",
                        principalColumns: new[] { "TenantId", "ApplicationId", "ConversationId" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_oc_messagingreplayevents_TenantId_ApplicationId_EventId",
                table: "oc_messagingreplayevents",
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
