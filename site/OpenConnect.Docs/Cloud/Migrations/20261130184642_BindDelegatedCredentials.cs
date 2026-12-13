using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenConnect.Docs.Cloud.Migrations
{
    /// <inheritdoc />
    public partial class BindDelegatedCredentials : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "DelegatedGrantTokenId",
                schema: "cloud",
                table: "credentials",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DelegatedTaskId",
                schema: "cloud",
                table: "credentials",
                type: "character varying(26)",
                maxLength: 26,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_credentials_TenantId_ApplicationId_DelegatedGrantTokenId_De~",
                schema: "cloud",
                table: "credentials",
                columns: new[] { "TenantId", "ApplicationId", "DelegatedGrantTokenId", "DelegatedTaskId" },
                unique: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_credentials_delegation_pair",
                schema: "cloud",
                table: "credentials",
                sql: "(\"DelegatedGrantTokenId\" IS NULL AND \"DelegatedTaskId\" IS NULL) OR (\"DelegatedGrantTokenId\" IS NOT NULL AND \"DelegatedTaskId\" IS NOT NULL)");

            migrationBuilder.AddForeignKey(
                name: "FK_credentials_application_grants_TenantId_ApplicationId_Deleg~",
                schema: "cloud",
                table: "credentials",
                columns: new[] { "TenantId", "ApplicationId", "DelegatedGrantTokenId" },
                principalSchema: "cloud",
                principalTable: "application_grants",
                principalColumns: new[] { "TenantId", "ApplicationId", "TokenId" },
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            throw new InvalidOperationException("Delegated credential bindings cannot be removed safely.");
        }
    }
}
