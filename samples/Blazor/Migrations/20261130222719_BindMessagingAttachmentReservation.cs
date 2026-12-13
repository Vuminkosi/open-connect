using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenConnect.Samples.Blazor.Migrations
{
    /// <inheritdoc />
    public partial class BindMessagingAttachmentReservation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ReservationDeviceId",
                table: "oc_messagingattachments",
                type: "TEXT",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReservationPrincipalId",
                table: "oc_messagingattachments",
                type: "TEXT",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TaskId",
                table: "oc_events",
                type: "TEXT",
                unicode: false,
                maxLength: 26,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ReservationDeviceId",
                table: "oc_messagingattachments");

            migrationBuilder.DropColumn(
                name: "ReservationPrincipalId",
                table: "oc_messagingattachments");

            migrationBuilder.DropColumn(
                name: "TaskId",
                table: "oc_events");
        }
    }
}
