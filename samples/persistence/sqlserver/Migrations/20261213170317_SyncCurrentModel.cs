using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenConnect.Samples.Persistence.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class SyncCurrentModel : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ReceiptPayload",
                schema: "openconnect",
                table: "Tasks",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReceiptStatus",
                schema: "openconnect",
                table: "Tasks",
                type: "nvarchar(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TaskId",
                schema: "openconnect",
                table: "Events",
                type: "varchar(26)",
                unicode: false,
                maxLength: 26,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CommandDigest",
                schema: "openconnect",
                table: "Approvals",
                type: "nvarchar(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CommandId",
                schema: "openconnect",
                table: "Approvals",
                type: "nvarchar(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ConsumedAtUtc",
                schema: "openconnect",
                table: "Approvals",
                type: "datetime2",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Approvals_TenantScope_PrincipalScope_TaskId_CommandId",
                schema: "openconnect",
                table: "Approvals",
                columns: new[] { "TenantScope", "PrincipalScope", "TaskId", "CommandId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Approvals_TenantScope_PrincipalScope_TaskId_CommandId",
                schema: "openconnect",
                table: "Approvals");

            migrationBuilder.DropColumn(
                name: "ReceiptPayload",
                schema: "openconnect",
                table: "Tasks");

            migrationBuilder.DropColumn(
                name: "ReceiptStatus",
                schema: "openconnect",
                table: "Tasks");

            migrationBuilder.DropColumn(
                name: "TaskId",
                schema: "openconnect",
                table: "Events");

            migrationBuilder.DropColumn(
                name: "CommandDigest",
                schema: "openconnect",
                table: "Approvals");

            migrationBuilder.DropColumn(
                name: "CommandId",
                schema: "openconnect",
                table: "Approvals");

            migrationBuilder.DropColumn(
                name: "ConsumedAtUtc",
                schema: "openconnect",
                table: "Approvals");
        }
    }
}
