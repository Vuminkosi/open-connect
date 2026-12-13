using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenConnect.Docs.Cloud.Migrations
{
    /// <inheritdoc />
    public partial class AddCloudSecurityEvidence : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "security_evidence_v1",
                schema: "cloud",
                columns: table => new
                {
                    TenantId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ApplicationId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    EventId = table.Column<Guid>(type: "uuid", nullable: false),
                    RequestId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    TraceId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    OccurredAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Capability = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Boundary = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    DetectorId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    DetectorVersion = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    PolicyRevision = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    InspectionStatus = table.Column<int>(type: "integer", nullable: false),
                    Decision = table.Column<int>(type: "integer", nullable: false),
                    EnforcementOutcome = table.Column<int>(type: "integer", nullable: false),
                    ReasonCode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    CategoryCountsJson = table.Column<string>(type: "character varying(4096)", maxLength: 4096, nullable: false),
                    DurationMs = table.Column<long>(type: "bigint", nullable: false),
                    IntegrityDigest = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_security_evidence_v1", x => new { x.TenantId, x.ApplicationId, x.EventId });
                });

            migrationBuilder.CreateIndex(
                name: "IX_security_evidence_v1_TenantId_Capability_OccurredAtUtc",
                schema: "cloud",
                table: "security_evidence_v1",
                columns: new[] { "TenantId", "Capability", "OccurredAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_security_evidence_v1_TenantId_EventId",
                schema: "cloud",
                table: "security_evidence_v1",
                columns: new[] { "TenantId", "EventId" });

            migrationBuilder.CreateIndex(
                name: "IX_security_evidence_v1_TenantId_OccurredAtUtc_EventId",
                schema: "cloud",
                table: "security_evidence_v1",
                columns: new[] { "TenantId", "OccurredAtUtc", "EventId" });

            migrationBuilder.CreateIndex(
                name: "IX_security_evidence_v1_TenantId_TraceId_OccurredAtUtc",
                schema: "cloud",
                table: "security_evidence_v1",
                columns: new[] { "TenantId", "TraceId", "OccurredAtUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "security_evidence_v1",
                schema: "cloud");
        }
    }
}
