using Microsoft.EntityFrameworkCore;
using OpenConnect.Abstractions.Documents;

namespace OpenConnect.Persistence.EFCore.Documents;

/// <summary>EF Core entity for durable tenant- and principal-owned document metadata.</summary>
public sealed class DocumentEntity
{
    public string TenantId { get; set; } = string.Empty;
    public string DocumentId { get; set; } = string.Empty;
    public string ApplicationId { get; set; } = string.Empty;
    public string OwnerPrincipalId { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public string ContentSha256 { get; set; } = string.Empty;
    public string StorageObjectId { get; set; } = string.Empty;
    public string StorageVersionId { get; set; } = string.Empty;
    public int State { get; set; }
    public long TransitionVersion { get; set; }
    public string? ReasonCode { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}

/// <summary>EF Core entity for durable idempotent document extraction jobs.</summary>
public sealed class DocumentJobEntity
{
    public string TenantId { get; set; } = string.Empty;
    public string JobId { get; set; } = string.Empty;
    public string DocumentId { get; set; } = string.Empty;
    public string ApplicationId { get; set; } = string.Empty;
    public string OwnerPrincipalId { get; set; } = string.Empty;
    public string OperationKind { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public string RequestFingerprint { get; set; } = string.Empty;
    public int MaxPages { get; set; } = DocumentServiceLimits.MaxPages;
    public string? SchemaJson { get; set; }
    public int State { get; set; }
    public long TransitionVersion { get; set; }
    public int AttemptCount { get; set; }
    public string? LeaseOwner { get; set; }
    public DateTime? LeaseExpiresAtUtc { get; set; }
    public string? ResultId { get; set; }
    public string? ReasonCode { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}

/// <summary>EF Core entity for durable document extraction results with source citations.</summary>
public sealed class DocumentResultEntity
{
    public string TenantId { get; set; } = string.Empty;
    public string ResultId { get; set; } = string.Empty;
    public string JobId { get; set; } = string.Empty;
    public string DocumentId { get; set; } = string.Empty;
    public string ApplicationId { get; set; } = string.Empty;
    public string OwnerPrincipalId { get; set; } = string.Empty;
    public int Visibility { get; set; }
    public string PayloadJson { get; set; } = "{}";
    public string CitationsJson { get; set; } = "[]";
    public string ContentSha256 { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; }
}

/// <summary>Model-builder extension registering durable document tables and concurrency/idempotency indexes.</summary>
public static class DocumentModelBuilderExtensions
{
    public static ModelBuilder ConfigureOpenConnectDocuments(this ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.Entity<DocumentEntity>(entity =>
        {
            entity.ToTable("documents");
            entity.HasKey(x => new { x.TenantId, x.DocumentId });
            entity.Property(x => x.TenantId).HasMaxLength(64).IsRequired();
            entity.Property(x => x.DocumentId).HasMaxLength(64).IsRequired();
            entity.Property(x => x.ApplicationId).HasMaxLength(128).IsRequired();
            entity.Property(x => x.OwnerPrincipalId).HasMaxLength(64).IsRequired();
            entity.Property(x => x.FileName).HasMaxLength(256).IsRequired();
            entity.Property(x => x.ContentType).HasMaxLength(128).IsRequired();
            entity.Property(x => x.ContentSha256).HasMaxLength(64).IsRequired();
            entity.Property(x => x.StorageObjectId).HasMaxLength(128).IsRequired();
            entity.Property(x => x.StorageVersionId).HasMaxLength(256).IsRequired();
            entity.Property(x => x.ReasonCode).HasMaxLength(64);
            entity.Property(x => x.TransitionVersion).IsConcurrencyToken();
            entity.HasIndex(x => new { x.TenantId, x.OwnerPrincipalId, x.CreatedAtUtc });
        });

        modelBuilder.Entity<DocumentJobEntity>(entity =>
        {
            entity.ToTable("document_jobs");
            entity.HasKey(x => new { x.TenantId, x.JobId });
            entity.Property(x => x.TenantId).HasMaxLength(64).IsRequired();
            entity.Property(x => x.JobId).HasMaxLength(64).IsRequired();
            entity.Property(x => x.DocumentId).HasMaxLength(64).IsRequired();
            entity.Property(x => x.ApplicationId).HasMaxLength(128).IsRequired();
            entity.Property(x => x.OwnerPrincipalId).HasMaxLength(64).IsRequired();
            entity.Property(x => x.OperationKind).HasMaxLength(64).IsRequired();
            entity.Property(x => x.IdempotencyKey).HasMaxLength(128).IsRequired();
            entity.Property(x => x.RequestFingerprint).HasMaxLength(64).IsRequired();
            entity.Property(x => x.MaxPages).HasDefaultValue(DocumentServiceLimits.MaxPages).IsRequired();
            entity.Property(x => x.LeaseOwner).HasMaxLength(128);
            entity.Property(x => x.ResultId).HasMaxLength(64);
            entity.Property(x => x.ReasonCode).HasMaxLength(64);
            entity.Property(x => x.TransitionVersion).IsConcurrencyToken();
            entity.HasIndex(x => new { x.TenantId, x.DocumentId, x.IdempotencyKey }).IsUnique();
            entity.HasIndex(x => new { x.TenantId, x.DocumentId, x.CreatedAtUtc });
        });

        modelBuilder.Entity<DocumentResultEntity>(entity =>
        {
            entity.ToTable("document_results");
            entity.HasKey(x => new { x.TenantId, x.ResultId });
            entity.Property(x => x.TenantId).HasMaxLength(64).IsRequired();
            entity.Property(x => x.ResultId).HasMaxLength(64).IsRequired();
            entity.Property(x => x.JobId).HasMaxLength(64).IsRequired();
            entity.Property(x => x.DocumentId).HasMaxLength(64).IsRequired();
            entity.Property(x => x.ApplicationId).HasMaxLength(128).IsRequired();
            entity.Property(x => x.OwnerPrincipalId).HasMaxLength(64).IsRequired();
            entity.Property(x => x.PayloadJson).IsRequired();
            entity.Property(x => x.CitationsJson).IsRequired();
            entity.Property(x => x.ContentSha256).HasMaxLength(64).IsRequired();
            entity.HasIndex(x => new { x.TenantId, x.DocumentId, x.JobId });
        });

        return modelBuilder;
    }
}
