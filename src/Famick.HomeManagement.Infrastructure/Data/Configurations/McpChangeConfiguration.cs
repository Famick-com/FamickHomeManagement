using Famick.HomeManagement.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Famick.HomeManagement.Infrastructure.Data.Configurations;

public class McpChangeConfiguration : IEntityTypeConfiguration<McpChange>
{
    public void Configure(EntityTypeBuilder<McpChange> builder)
    {
        builder.ToTable("mcp_changes");

        builder.HasKey(c => c.Id);

        builder.Property(c => c.Id)
            .HasColumnName("id")
            .HasColumnType("uuid")
            .IsRequired();

        builder.Property(c => c.TenantId)
            .HasColumnName("tenant_id")
            .HasColumnType("uuid")
            .IsRequired();

        builder.Property(c => c.UserId)
            .HasColumnName("user_id")
            .HasColumnType("uuid")
            .IsRequired();

        builder.Property(c => c.CredentialId)
            .HasColumnName("credential_id")
            .HasColumnType("uuid")
            .IsRequired();

        builder.Property(c => c.Tool)
            .HasColumnName("tool")
            .HasColumnType("character varying(64)")
            .HasMaxLength(64)
            .IsRequired();

        builder.Property(c => c.RecordType)
            .HasColumnName("record_type")
            .HasColumnType("character varying(64)")
            .HasMaxLength(64)
            .IsRequired();

        builder.Property(c => c.RecordId)
            .HasColumnName("record_id")
            .HasColumnType("uuid")
            .IsRequired();

        builder.Property(c => c.CreatedAt)
            .HasColumnName("created_at")
            .HasColumnType("timestamp with time zone")
            .IsRequired()
            .HasDefaultValueSql("CURRENT_TIMESTAMP");

        builder.Property(c => c.UpdatedAt)
            .HasColumnName("updated_at")
            .HasColumnType("timestamp with time zone")
            .IsRequired()
            .HasDefaultValueSql("CURRENT_TIMESTAMP");

        // A credential's latest changes, which is how they're shown and how old ones are cleared
        builder.HasIndex(c => new { c.TenantId, c.CredentialId, c.CreatedAt })
            .HasDatabaseName("ix_mcp_changes_tenant_credential_created");

        builder.HasIndex(c => c.UserId)
            .HasDatabaseName("ix_mcp_changes_user_id");

        builder.HasOne(c => c.User)
            .WithMany()
            .HasForeignKey(c => c.UserId)
            .OnDelete(DeleteBehavior.Cascade)
            .HasConstraintName("fk_mcp_changes_user");
    }
}
