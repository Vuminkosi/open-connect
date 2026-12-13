using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenConnect.Docs.Cloud.Migrations
{
    /// <inheritdoc />
    public partial class BindApplicationPrincipals : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "application_principals",
                schema: "cloud",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    PrincipalId = table.Column<string>(type: "character varying(26)", maxLength: 26, nullable: false),
                    ApplicationId = table.Column<Guid>(type: "uuid", nullable: false),
                    SubjectIssuer = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false),
                    SubjectId = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                    SubjectHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_application_principals", x => new { x.TenantId, x.PrincipalId });
                    table.UniqueConstraint("AK_application_principals_TenantId_ApplicationId_PrincipalId", x => new { x.TenantId, x.ApplicationId, x.PrincipalId });
                    table.ForeignKey(
                        name: "FK_application_principals_applications_TenantId_ApplicationId",
                        columns: x => new { x.TenantId, x.ApplicationId },
                        principalSchema: "cloud",
                        principalTable: "applications",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_application_grants_TenantId_ApplicationId_PrincipalId",
                schema: "cloud",
                table: "application_grants",
                columns: new[] { "TenantId", "ApplicationId", "PrincipalId" });

            migrationBuilder.CreateIndex(
                name: "IX_application_principals_TenantId_ApplicationId_SubjectHash",
                schema: "cloud",
                table: "application_principals",
                columns: new[] { "TenantId", "ApplicationId", "SubjectHash" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_application_grants_application_principals_TenantId_Applicat~",
                schema: "cloud",
                table: "application_grants",
                columns: new[] { "TenantId", "ApplicationId", "PrincipalId" },
                principalSchema: "cloud",
                principalTable: "application_principals",
                principalColumns: new[] { "TenantId", "ApplicationId", "PrincipalId" },
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            throw new NotSupportedException("Application principal bindings must be retained during rollback.");
        }
    }
}
