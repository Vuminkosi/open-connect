using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenConnect.Docs.AssistantHost.Migrations
{
    /// <inheritdoc />
    public partial class BindMessagingAttachmentReservation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ReservationDeviceId",
                schema: "openconnect",
                table: "MessagingAttachments",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReservationPrincipalId",
                schema: "openconnect",
                table: "MessagingAttachments",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ReservationDeviceId",
                schema: "openconnect",
                table: "MessagingAttachments");

            migrationBuilder.DropColumn(
                name: "ReservationPrincipalId",
                schema: "openconnect",
                table: "MessagingAttachments");
        }
    }
}
