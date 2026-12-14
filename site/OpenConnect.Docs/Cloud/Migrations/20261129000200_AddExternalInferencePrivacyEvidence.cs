using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace OpenConnect.Docs.Cloud.Migrations;

[DbContext(typeof(CloudControlPlaneDbContext))]
[Migration("20261129000200_AddExternalInferencePrivacyEvidence")]
public sealed class AddExternalInferencePrivacyEvidence : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE cloud.external_inference_privacy_evidence (
            "Sequence" bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            "TenantId" uuid NOT NULL, "ApplicationId" uuid NOT NULL, "RequestId" uuid NOT NULL,
            "Provider" text NOT NULL CHECK ("Provider" = 'meta-model-api'), "ModelId" varchar(256) NOT NULL,
            "Outcome" varchar(32) NOT NULL CHECK ("Outcome" IN ('allowed', 'privacy_blocked', 'detector_unavailable')),
            "TraceId" varchar(32) NOT NULL, "OccurredAt" timestamptz NOT NULL,
            "FingerprintKeyId" varchar(64) NOT NULL, "RequestFingerprint" bytea NOT NULL CHECK (octet_length("RequestFingerprint") = 32),
            FOREIGN KEY ("TenantId", "ApplicationId") REFERENCES cloud.applications ("TenantId", "Id") ON DELETE RESTRICT
        );
        CREATE INDEX cloud_external_inference_privacy_scope ON cloud.external_inference_privacy_evidence
            ("TenantId", "ApplicationId", "RequestId", "Provider", "ModelId", "Sequence" DESC);
        CREATE TRIGGER cloud_external_inference_privacy_append_only BEFORE UPDATE OR DELETE ON cloud.external_inference_privacy_evidence
            FOR EACH ROW EXECUTE FUNCTION cloud.reject_privacy_evidence_mutation();
        CREATE TRIGGER cloud_external_inference_privacy_no_truncate BEFORE TRUNCATE ON cloud.external_inference_privacy_evidence
            FOR EACH STATEMENT EXECUTE FUNCTION cloud.reject_privacy_evidence_mutation();
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("External inference privacy evidence must be retained during rollback.");
}
