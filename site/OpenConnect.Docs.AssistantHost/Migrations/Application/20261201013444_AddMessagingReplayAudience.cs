using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenConnect.Docs.AssistantHost.Migrations.Application
{
    /// <inheritdoc />
    public partial class AddMessagingReplayAudience : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AudienceJson",
                schema: "openconnect",
                table: "MessagingReplayEvents",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            throw new System.NotSupportedException("Downgrading would remove replay audience restrictions.");
        }
    }
}
