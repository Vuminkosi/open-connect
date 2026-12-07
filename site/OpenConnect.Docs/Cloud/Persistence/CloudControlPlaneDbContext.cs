using Microsoft.EntityFrameworkCore;

namespace OpenConnect.Docs.Cloud;

public sealed class CloudControlPlaneDbContext(DbContextOptions<CloudControlPlaneDbContext> options) : DbContext(options)
{
    public DbSet<CloudTenant> Tenants => Set<CloudTenant>();
    public DbSet<CloudRegionPolicy> RegionPolicies => Set<CloudRegionPolicy>();
    public DbSet<CloudMembership> Memberships => Set<CloudMembership>();
    public DbSet<CloudLocalAccount> LocalAccounts => Set<CloudLocalAccount>();
    public DbSet<CloudMembershipRevision> MembershipRevisions => Set<CloudMembershipRevision>();
    public DbSet<CloudInvitation> Invitations => Set<CloudInvitation>();
    public DbSet<CloudApplication> Applications => Set<CloudApplication>();
    public DbSet<CloudApplicationPrincipal> ApplicationPrincipals => Set<CloudApplicationPrincipal>();
    public DbSet<CloudApplicationGrant> ApplicationGrants => Set<CloudApplicationGrant>();
    public DbSet<CloudAuditEvent> AuditEvents => Set<CloudAuditEvent>();
    public DbSet<CloudCapabilityDefinition> Capabilities => Set<CloudCapabilityDefinition>();
    public DbSet<CloudCatalogRegionRevision> CatalogRegionRevisions => Set<CloudCatalogRegionRevision>();
    public DbSet<CloudTenantEntitlement> TenantEntitlements => Set<CloudTenantEntitlement>();
    public DbSet<CloudTenantCapabilitySelection> TenantCapabilitySelections => Set<CloudTenantCapabilitySelection>();
    public DbSet<CloudApplicationCapabilitySelection> ApplicationCapabilitySelections => Set<CloudApplicationCapabilitySelection>();
    public DbSet<CloudCredential> Credentials => Set<CloudCredential>();
    public DbSet<CloudQuotaBucket> QuotaBuckets => Set<CloudQuotaBucket>();
    public DbSet<CloudQuotaReservation> QuotaReservations => Set<CloudQuotaReservation>();
    public DbSet<CloudExecutionClaim> ExecutionClaims => Set<CloudExecutionClaim>();
    public DbSet<CloudExecutionCompletion> ExecutionCompletions => Set<CloudExecutionCompletion>();
    public DbSet<CloudExecutionConsumption> ExecutionConsumptions => Set<CloudExecutionConsumption>();
    public DbSet<CloudUsageRecord> UsageRecords => Set<CloudUsageRecord>();
    public DbSet<CloudWorkerDeployment> WorkerDeployments => Set<CloudWorkerDeployment>();
    public DbSet<CloudPrivacyEvidence> PrivacyEvidence => Set<CloudPrivacyEvidence>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("cloud");

        modelBuilder.Entity<CloudTenant>(entity =>
        {
            entity.ToTable("tenants");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Name).HasMaxLength(200).IsRequired();
            entity.Property(x => x.CreatedAt).IsRequired();
        });

        modelBuilder.Entity<CloudRegionPolicy>(entity =>
        {
            entity.ToTable("region_policies", table => table.HasCheckConstraint("ck_region_policy_revision", "\"Revision\" > 0"));
            entity.HasKey(x => x.TenantId);
            entity.Property(x => x.AllowedRegions).HasColumnType("jsonb").IsRequired();
            entity.Property(x => x.Revision).IsConcurrencyToken();
            entity.HasOne<CloudTenant>().WithOne().HasForeignKey<CloudRegionPolicy>(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<CloudMembership>(entity =>
        {
            entity.ToTable("memberships", table => table.HasCheckConstraint(
                "ck_cloud_memberships_role", "\"Role\" IN ('Owner', 'Administrator', 'SecurityAnalyst', 'Developer', 'BillingReader')"));
            entity.HasKey(x => new { x.TenantId, x.SubjectIssuer, x.SubjectId });
            entity.Property(x => x.SubjectIssuer).HasMaxLength(2048).IsRequired();
            entity.Property(x => x.SubjectId).HasMaxLength(1024).IsRequired();
            entity.Property(x => x.Role).HasMaxLength(32).IsRequired();
            entity.Property(x => x.Revision).HasDefaultValue(1).IsConcurrencyToken();
            entity.HasIndex(x => new { x.SubjectIssuer, x.SubjectId });
            entity.HasOne<CloudTenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<CloudLocalAccount>(entity =>
        {
            entity.ToTable("local_accounts", table =>
            {
                table.HasCheckConstraint("ck_cloud_local_accounts_security_stamp", "octet_length(\"SecurityStamp\") = 64");
                table.HasCheckConstraint("ck_cloud_local_accounts_failed_count", "\"FailedCount\" >= 0");
            });
            entity.HasKey(x => x.Id);
            entity.Property(x => x.EmailNormalized).HasMaxLength(320).IsRequired();
            entity.Property(x => x.EmailDisplay).HasMaxLength(320).IsRequired();
            entity.Property(x => x.PasswordHash).HasMaxLength(256).IsRequired();
            entity.Property(x => x.SecurityStamp).HasMaxLength(64).IsRequired();
            entity.Property(x => x.FailedCount).HasDefaultValue(0);
            entity.Property(x => x.PasswordUpdatedAt).IsRequired();
            entity.Property(x => x.CreatedAt).IsRequired();
            entity.Property(x => x.UpdatedAt).IsRequired();
            entity.HasIndex(x => x.EmailNormalized).IsUnique();
            entity.HasIndex(x => x.IsBootstrap).IsUnique().HasFilter("\"IsBootstrap\"");
        });

        modelBuilder.Entity<CloudMembershipRevision>(entity =>
        {
            entity.ToTable("membership_revisions");
            entity.HasKey(x => new { x.TenantId, x.SubjectHash });
            entity.Property(x => x.SubjectHash).HasMaxLength(64).IsRequired();
            entity.Property(x => x.LastRevision).IsConcurrencyToken();
            entity.HasOne<CloudTenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<CloudInvitation>(entity =>
        {
            entity.ToTable("invitations", table => table.HasCheckConstraint(
                "ck_cloud_invitations_role", "\"Role\" IN ('Owner', 'Administrator', 'SecurityAnalyst', 'Developer', 'BillingReader')"));
            entity.HasKey(x => x.Id);
            entity.Property(x => x.SubjectIssuer).HasMaxLength(2048).IsRequired();
            entity.Property(x => x.SubjectId).HasMaxLength(1024).IsRequired();
            entity.Property(x => x.Role).HasMaxLength(32).IsRequired();
            entity.Property(x => x.SecretHash).HasColumnType("bytea").IsRequired();
            entity.Property(x => x.AcceptedAt).IsConcurrencyToken();
            entity.Property(x => x.Revision).HasDefaultValue(1).IsConcurrencyToken();
            entity.HasOne<CloudTenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<CloudApplication>(entity =>
        {
            entity.ToTable("applications", table => table.HasCheckConstraint(
                "ck_cloud_applications_environment", "\"Environment\" IN ('Development', 'Staging', 'Production')"));
            entity.HasKey(x => x.Id);
            entity.HasAlternateKey(x => new { x.TenantId, x.Id });
            entity.Property(x => x.Name).HasMaxLength(200).IsRequired();
            entity.Property(x => x.Environment).HasMaxLength(16).IsRequired();
            entity.Property(x => x.CreatedAt).IsRequired();
            entity.HasOne<CloudTenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(x => new { x.TenantId, x.Name });
        });

        modelBuilder.Entity<CloudApplicationPrincipal>(entity =>
        {
            entity.ToTable("application_principals");
            entity.HasKey(x => new { x.TenantId, x.PrincipalId });
            entity.HasAlternateKey(x => new { x.TenantId, x.ApplicationId, x.PrincipalId });
            entity.Property(x => x.PrincipalId).HasMaxLength(26).IsRequired();
            entity.Property(x => x.SubjectIssuer).HasMaxLength(2048).IsRequired();
            entity.Property(x => x.SubjectId).HasMaxLength(1024).IsRequired();
            entity.Property(x => x.SubjectHash).HasMaxLength(64).IsRequired();
            entity.HasIndex(x => new { x.TenantId, x.ApplicationId, x.SubjectHash }).IsUnique();
            entity.HasOne<CloudApplication>().WithMany().HasForeignKey(x => new { x.TenantId, x.ApplicationId })
                .HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<CloudApplicationGrant>(entity =>
        {
            entity.ToTable("application_grants");
            entity.HasKey(x => new { x.TenantId, x.ApplicationId, x.TokenId });
            entity.Property(x => x.TokenId).HasMaxLength(256).IsRequired();
            entity.Property(x => x.PrincipalId).HasMaxLength(26).IsRequired();
            entity.Property(x => x.SubjectIssuer).HasMaxLength(2048).IsRequired();
            entity.Property(x => x.SubjectId).HasMaxLength(1024).IsRequired();
            entity.Property(x => x.Scope).HasMaxLength(512).IsRequired();
            entity.Property(x => x.DeviceId).HasMaxLength(256);
            entity.HasOne<CloudApplication>().WithMany().HasForeignKey(x => new { x.TenantId, x.ApplicationId })
                .HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<CloudApplicationPrincipal>().WithMany().HasForeignKey(x => new { x.TenantId, x.ApplicationId, x.PrincipalId })
                .HasPrincipalKey(x => new { x.TenantId, x.ApplicationId, x.PrincipalId }).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<CloudAuditEvent>(entity =>
        {
            entity.ToTable("audit_events");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.SubjectIssuer).HasMaxLength(2048).IsRequired();
            entity.Property(x => x.SubjectId).HasMaxLength(1024).IsRequired();
            entity.Property(x => x.ActorRole).HasMaxLength(32).IsRequired();
            entity.Property(x => x.Action).HasMaxLength(80).IsRequired();
            entity.Property(x => x.ResourceId).HasMaxLength(128);
            entity.Property(x => x.Outcome).HasMaxLength(32).IsRequired();
            entity.Property(x => x.TraceId).HasMaxLength(128);
            entity.Property(x => x.OccurredAt).IsRequired();
            entity.HasIndex(x => new { x.TenantId, x.OccurredAt });
        });

        modelBuilder.Entity<CloudCapabilityDefinition>(entity =>
        {
            entity.ToTable("capabilities");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasMaxLength(80);
            entity.Property(x => x.Name).HasMaxLength(120).IsRequired();
            entity.Property(x => x.Description).HasMaxLength(1000).IsRequired();
            entity.Property(x => x.ContractVersion).HasMaxLength(32).IsRequired();
            entity.Property(x => x.BillingUnit).HasMaxLength(80).IsRequired();
            entity.Property(x => x.PlatformAvailability).HasMaxLength(32).IsRequired();
            entity.Property(x => x.Dependencies).HasColumnType("jsonb").IsRequired();
            entity.Property(x => x.Modalities).HasColumnType("jsonb").IsRequired();
            entity.Property(x => x.ModalitiesVerified).IsRequired();
            entity.Property(x => x.AllowedRegions).HasColumnType("jsonb").IsRequired();
            entity.Property(x => x.AllowedRegionsVerified).IsRequired();
        });

        modelBuilder.Entity<CloudCatalogRegionRevision>(entity =>
        {
            entity.ToTable("catalog_region_revisions", table => table.HasCheckConstraint("ck_catalog_region_revision", "\"Revision\" > 0"));
            entity.HasKey(x => x.CapabilityId);
            entity.Property(x => x.CapabilityId).HasMaxLength(80);
            entity.HasOne<CloudCapabilityDefinition>().WithOne().HasForeignKey<CloudCatalogRegionRevision>(x => x.CapabilityId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<CloudPrivacyEvidence>(entity =>
        {
            entity.ToTable("privacy_evidence", table => table.HasCheckConstraint("ck_privacy_evidence_outcome", "\"Outcome\" IN ('allowed', 'privacy_blocked', 'detector_unavailable')"));
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Outcome).HasMaxLength(32).IsRequired();
            entity.Property(x => x.TraceId).HasMaxLength(32).IsRequired();
            entity.Property(x => x.CategoryCounts).HasColumnType("jsonb");
            entity.HasIndex(x => new { x.TenantId, x.ApplicationId, x.OccurredAt });
            entity.HasIndex(x => new { x.TenantId, x.OccurredAt, x.Id });
            entity.HasOne<CloudApplication>().WithMany().HasPrincipalKey(x => new { x.TenantId, x.Id })
                .HasForeignKey(x => new { x.TenantId, x.ApplicationId }).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<CloudWorkerDeployment>(entity =>
        {
            entity.ToTable("worker_deployments", table => table.HasCheckConstraint("ck_worker_deployment_concurrency", "\"ConcurrencyLimit\" > 0 AND \"Revision\" > 0"));
            entity.HasKey(x => x.Id);
            entity.Property(x => x.CapabilityId).HasMaxLength(80).IsRequired();
            entity.Property(x => x.EndpointReference).HasMaxLength(128).IsRequired();
            entity.Property(x => x.Transport).HasMaxLength(32).IsRequired();
            entity.Property(x => x.Region).HasMaxLength(80).IsRequired();
            entity.Property(x => x.ContractVersion).HasMaxLength(32).IsRequired();
            entity.Property(x => x.ModelId).HasMaxLength(256);
            entity.Property(x => x.ModelRevision).HasMaxLength(256);
            entity.Property(x => x.ModelDigest).HasMaxLength(71);
            entity.Property(x => x.ImageDigest).HasMaxLength(71).IsRequired();
            entity.Property(x => x.Revision).IsConcurrencyToken();
            entity.HasIndex(x => new { x.CapabilityId, x.Region, x.Enabled });
            entity.HasIndex(x => x.EndpointReference).IsUnique();
            entity.HasOne<CloudCapabilityDefinition>().WithMany().HasForeignKey(x => x.CapabilityId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<CloudTenantEntitlement>(entity =>
        {
            entity.ToTable("tenant_entitlements");
            entity.HasKey(x => new { x.TenantId, x.CapabilityId });
            entity.Property(x => x.CapabilityId).HasMaxLength(80);
            entity.Property(x => x.Revision).IsConcurrencyToken();
            entity.HasOne<CloudTenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<CloudCapabilityDefinition>().WithMany().HasForeignKey(x => x.CapabilityId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<CloudTenantCapabilitySelection>(entity =>
        {
            entity.ToTable("tenant_capability_selections");
            entity.HasKey(x => new { x.TenantId, x.CapabilityId });
            entity.Property(x => x.CapabilityId).HasMaxLength(80);
            entity.Property(x => x.Revision).IsConcurrencyToken();
            entity.HasOne<CloudTenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<CloudCapabilityDefinition>().WithMany().HasForeignKey(x => x.CapabilityId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<CloudApplicationCapabilitySelection>(entity =>
        {
            entity.ToTable("application_capability_selections");
            entity.HasKey(x => new { x.TenantId, x.ApplicationId, x.CapabilityId });
            entity.Property(x => x.CapabilityId).HasMaxLength(80);
            entity.Property(x => x.Revision).IsConcurrencyToken();
            entity.HasOne<CloudApplication>().WithMany()
                .HasPrincipalKey(x => new { x.TenantId, x.Id })
                .HasForeignKey(x => new { x.TenantId, x.ApplicationId }).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<CloudCapabilityDefinition>().WithMany().HasForeignKey(x => x.CapabilityId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<CloudQuotaBucket>(entity =>
        {
            entity.ToTable("quota_buckets", table =>
            {
                table.HasCheckConstraint("ck_quota_bucket_amounts", "\"Limit\" >= 0 AND \"Consumed\" >= 0 AND \"Reserved\" >= 0 AND \"Consumed\" <= \"Limit\" - \"Reserved\"");
                table.HasCheckConstraint("ck_quota_bucket_period", "\"PeriodStart\" < \"PeriodEnd\"");
            });
            entity.HasKey(x => x.Id);
            entity.HasAlternateKey(x => new { x.TenantId, x.ApplicationId, x.Id });
            entity.Property(x => x.CapabilityId).HasMaxLength(80).IsRequired();
            entity.Property(x => x.Unit).HasMaxLength(80).IsRequired();
            entity.Property(x => x.Revision).HasDefaultValue(1L).IsConcurrencyToken();
            entity.HasIndex(x => new { x.TenantId, x.ApplicationId, x.CapabilityId, x.Unit, x.PeriodStart }).IsUnique();
            entity.HasOne<CloudApplication>().WithMany().HasPrincipalKey(x => new { x.TenantId, x.Id })
                .HasForeignKey(x => new { x.TenantId, x.ApplicationId }).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<CloudCapabilityDefinition>().WithMany().HasForeignKey(x => x.CapabilityId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<CloudQuotaReservation>(entity =>
        {
            entity.ToTable("quota_reservations", table => table.HasCheckConstraint("ck_quota_reservation_amounts",
                "\"Amount\" > 0 AND (\"Actual\" IS NULL OR (\"Actual\" >= 0 AND \"Actual\" <= \"Amount\")) AND ((\"Actual\" IS NULL) = (\"FinalizedAt\" IS NULL)) AND (\"RequestFingerprint\" IS NULL OR octet_length(\"RequestFingerprint\") = 32)"));
            entity.HasKey(x => x.Id);
            entity.HasAlternateKey(x => new { x.TenantId, x.ApplicationId, x.Id });
            entity.Property(x => x.RequestFingerprint).HasColumnType("bytea");
            entity.Property(x => x.FingerprintKeyId).HasMaxLength(64);
            entity.HasIndex(x => new { x.TenantId, x.ApplicationId, x.RequestId }).IsUnique();
            entity.HasOne<CloudQuotaBucket>().WithMany().HasPrincipalKey(x => new { x.TenantId, x.ApplicationId, x.Id })
                .HasForeignKey(x => new { x.TenantId, x.ApplicationId, x.BucketId }).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<CloudApplication>().WithMany().HasPrincipalKey(x => new { x.TenantId, x.Id })
                .HasForeignKey(x => new { x.TenantId, x.ApplicationId }).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<CloudExecutionClaim>(entity =>
        {
            entity.ToTable("execution_claims", table => table.HasCheckConstraint("ck_execution_claim_deployment", "(\"DeploymentId\" IS NULL) = (\"Region\" IS NULL)"));
            entity.HasKey(x => x.ReservationId);
            entity.HasIndex(x => x.ClaimId).IsUnique();
            entity.Property(x => x.Region).HasMaxLength(80);
            entity.HasOne<CloudWorkerDeployment>().WithMany().HasForeignKey(x => x.DeploymentId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<CloudQuotaReservation>().WithMany().HasPrincipalKey(x => new { x.TenantId, x.ApplicationId, x.Id })
                .HasForeignKey(x => new { x.TenantId, x.ApplicationId, x.ReservationId }).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<CloudExecutionConsumption>(entity =>
        {
            entity.ToTable("execution_consumptions");
            entity.HasKey(x => x.ReservationId);
            entity.HasOne<CloudExecutionClaim>().WithOne().HasForeignKey<CloudExecutionConsumption>(x => x.ReservationId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<CloudWorkerDeployment>().WithMany().HasForeignKey(x => x.DeploymentId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<CloudExecutionCompletion>(entity =>
        {
            entity.ToTable("execution_completions", table => table.HasCheckConstraint("ck_execution_completion_outcome", "\"Outcome\" = 'completed'"));
            entity.HasKey(x => x.ReservationId);
            entity.Property(x => x.Outcome).HasMaxLength(16).IsRequired();
            entity.HasOne<CloudExecutionClaim>().WithOne().HasForeignKey<CloudExecutionCompletion>(x => x.ReservationId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<CloudUsageRecord>(entity =>
        {
            entity.ToTable("usage_records", table => table.HasCheckConstraint("ck_usage_quantity", "\"Quantity\" >= 0"));
            entity.HasKey(x => x.ReservationId);
            entity.Property(x => x.Provenance).HasMaxLength(32).IsRequired();
            entity.Property(x => x.CapabilityId).HasMaxLength(80);
            entity.Property(x => x.Unit).HasMaxLength(80);
            entity.HasIndex(x => new { x.TenantId, x.ApplicationId, x.RecordedAt });
            entity.HasOne<CloudQuotaReservation>().WithMany().HasPrincipalKey(x => new { x.TenantId, x.ApplicationId, x.Id })
                .HasForeignKey(x => new { x.TenantId, x.ApplicationId, x.ReservationId }).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<CloudCredential>(entity =>
        {
            entity.ToTable("credentials", table => table.HasCheckConstraint("CK_credentials_delegation_pair",
                "(\"DelegatedGrantTokenId\" IS NULL AND \"DelegatedTaskId\" IS NULL) OR (\"DelegatedGrantTokenId\" IS NOT NULL AND \"DelegatedTaskId\" IS NOT NULL)"));
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Environment).HasMaxLength(16).IsRequired();
            entity.Property(x => x.KeyHash).HasColumnType("bytea").IsRequired();
            entity.Property(x => x.Fingerprint).HasMaxLength(16).IsRequired();
            entity.Property(x => x.Scopes).HasColumnType("jsonb").IsRequired();
            entity.Property(x => x.IssuedAt).IsRequired();
            entity.Property(x => x.DelegatedGrantTokenId).HasMaxLength(256);
            entity.Property(x => x.DelegatedTaskId).HasMaxLength(26);
            entity.HasOne<CloudApplication>().WithMany()
                .HasPrincipalKey(x => new { x.TenantId, x.Id })
                .HasForeignKey(x => new { x.TenantId, x.ApplicationId }).OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(x => new { x.TenantId, x.ApplicationId });
            entity.HasOne<CloudApplicationGrant>().WithMany()
                .HasForeignKey(x => new { x.TenantId, x.ApplicationId, x.DelegatedGrantTokenId })
                .HasPrincipalKey(x => new { x.TenantId, x.ApplicationId, x.TokenId }).OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(x => new { x.TenantId, x.ApplicationId, x.DelegatedGrantTokenId, x.DelegatedTaskId }).IsUnique();
        });

        modelBuilder.ConfigureCloudSecurityEvidence();
    }
}

public sealed class CloudTenant
{
    public Guid Id { get; set; }
    public required string Name { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class CloudMembership
{
    public Guid TenantId { get; set; }
    public required string SubjectIssuer { get; set; }
    public required string SubjectId { get; set; }
    public required string Role { get; set; }
    public int Revision { get; set; } = 1;
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class CloudMembershipRevision
{
    public Guid TenantId { get; set; }
    public required string SubjectHash { get; set; }
    public int LastRevision { get; set; }
}

public sealed class CloudInvitation
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public required string SubjectIssuer { get; set; }
    public required string SubjectId { get; set; }
    public required string Role { get; set; }
    public required byte[] SecretHash { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? AcceptedAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public int Revision { get; set; } = 1;
}

public sealed class CloudApplication
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public required string Name { get; set; }
    public required string Environment { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class CloudApplicationGrant
{
    public Guid TenantId { get; set; }
    public Guid ApplicationId { get; set; }
    public required string TokenId { get; set; }
    public required string PrincipalId { get; set; }
    public required string SubjectIssuer { get; set; }
    public required string SubjectId { get; set; }
    public int MembershipRevision { get; set; }
    public required string Scope { get; set; }
    public string? DeviceId { get; set; }
    public long ExpiresAtUnix { get; set; }
    public long? StrongAuthenticatedAtUnix { get; set; }
    public bool Revoked { get; set; }
}

public sealed class CloudApplicationPrincipal
{
    public Guid TenantId { get; set; }
    public Guid ApplicationId { get; set; }
    public required string PrincipalId { get; set; }
    public required string SubjectIssuer { get; set; }
    public required string SubjectId { get; set; }
    public required string SubjectHash { get; set; }
}

public sealed class CloudAuditEvent
{
    public Guid Id { get; set; }
    public Guid? TenantId { get; set; }
    public required string SubjectIssuer { get; set; }
    public required string SubjectId { get; set; }
    public required string ActorRole { get; set; }
    public required string Action { get; set; }
    public string? ResourceId { get; set; }
    public required string Outcome { get; set; }
    public string? TraceId { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
}
