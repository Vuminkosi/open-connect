using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenConnect.Docs.AssistantHost.Migrations.Application
{
    /// <inheritdoc />
    public partial class PreserveTaskEventBinding : Migration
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
            throw new NotSupportedException("Task event bindings must be retained during rollback.");
        }
    }
}
