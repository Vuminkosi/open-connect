using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenConnect.Docs.AssistantHost.Migrations.Application
{
    /// <inheritdoc />
    public partial class MarkReplayJournalCoverage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "ReplayJournalStartedAtCreation",
                schema: "openconnect",
                table: "MessagingConversations",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            throw new System.NotSupportedException("Downgrading would remove replay history coverage information.");
        }
    }
}
