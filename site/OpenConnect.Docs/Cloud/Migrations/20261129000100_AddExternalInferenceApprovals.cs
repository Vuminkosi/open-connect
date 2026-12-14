using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace OpenConnect.Docs.Cloud.Migrations;

[DbContext(typeof(CloudControlPlaneDbContext))]
[Migration("20261129000100_AddExternalInferenceApprovals")]
public sealed class AddExternalInferenceApprovals : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE cloud.external_inference_approvals (
            "TenantId" uuid NOT NULL,
            "ApplicationId" uuid NOT NULL,
            "Provider" text NOT NULL CHECK ("Provider" = 'meta-model-api'),
            "ModelId" varchar(256) NOT NULL,
            "Allowed" boolean NOT NULL,
            "Revision" integer NOT NULL CHECK ("Revision" > 0),
            PRIMARY KEY ("TenantId", "ApplicationId", "Provider", "ModelId"),
            FOREIGN KEY ("TenantId", "ApplicationId") REFERENCES cloud.applications ("TenantId", "Id") ON DELETE RESTRICT
        );
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("External inference approvals must be retained during application rollback.");
}
