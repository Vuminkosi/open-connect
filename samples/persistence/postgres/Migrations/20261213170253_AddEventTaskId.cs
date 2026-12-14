using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenConnect.Samples.Persistence.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class AddEventTaskId : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "TaskId",
                schema: "openconnect",
                table: "Events",
                type: "character varying(26)",
                unicode: false,
                maxLength: 26,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "TaskId",
                schema: "openconnect",
                table: "Events");
        }
    }
}
