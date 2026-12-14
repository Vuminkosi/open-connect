using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenConnect.Docs.AssistantHost.Migrations.Application
{
    /// <inheritdoc />
    public partial class AddMetering : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "BudgetAccounts",
                schema: "openconnect",
                columns: table => new
                {
                    TenantId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ScopeKey = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    Limit = table.Column<decimal>(type: "numeric", nullable: false),
                    Spent = table.Column<decimal>(type: "numeric", nullable: false),
                    Reserved = table.Column<decimal>(type: "numeric", nullable: false),
                    IsBlocked = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BudgetAccounts", x => new { x.TenantId, x.ScopeKey });
                });

            migrationBuilder.CreateTable(
                name: "BudgetReservations",
                schema: "openconnect",
                columns: table => new
                {
                    ReservationId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ScopeKey = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    Amount = table.Column<decimal>(type: "numeric", nullable: false),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BudgetReservations", x => x.ReservationId);
                });

            migrationBuilder.CreateTable(
                name: "UsageLedger",
                schema: "openconnect",
                columns: table => new
                {
                    EventId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    TenantId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    AttemptId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Provider = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Model = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    InputTokens = table.Column<decimal>(type: "numeric", nullable: true),
                    OutputTokens = table.Column<decimal>(type: "numeric", nullable: true),
                    CacheReadTokens = table.Column<decimal>(type: "numeric", nullable: true),
                    CacheWriteTokens = table.Column<decimal>(type: "numeric", nullable: true),
                    Cost = table.Column<decimal>(type: "numeric", nullable: true),
                    CostState = table.Column<int>(type: "integer", nullable: false),
                    Provenance = table.Column<int>(type: "integer", nullable: false),
                    RecordedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_UsageLedger", x => x.EventId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_BudgetReservations_TenantId_ScopeKey",
                schema: "openconnect",
                table: "BudgetReservations",
                columns: new[] { "TenantId", "ScopeKey" });

            migrationBuilder.CreateIndex(
                name: "IX_UsageLedger_TenantId",
                schema: "openconnect",
                table: "UsageLedger",
                column: "TenantId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "BudgetAccounts",
                schema: "openconnect");

            migrationBuilder.DropTable(
                name: "BudgetReservations",
                schema: "openconnect");

            migrationBuilder.DropTable(
                name: "UsageLedger",
                schema: "openconnect");
        }
    }
}
