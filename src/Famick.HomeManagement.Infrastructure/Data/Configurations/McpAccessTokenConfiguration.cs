using Famick.HomeManagement.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Famick.HomeManagement.Infrastructure.Data.Configurations;

public class McpAccessTokenConfiguration : IEntityTypeConfiguration<McpAccessToken>
{
    public void Configure(EntityTypeBuilder<McpAccessToken> builder)
    {
        builder.ToTable("mcp_access_tokens");

        builder.HasKey(t => t.Id);

        builder.Property(t => t.Id)
            .HasColumnName("id")
            .HasColumnType("uuid")
            .IsRequired();

        builder.Property(t => t.TenantId)
            .HasColumnName("tenant_id")
            .HasColumnType("uuid")
            .IsRequired();

        builder.Property(t => t.UserId)
            .HasColumnName("user_id")
            .HasColumnType("uuid")
            .IsRequired();

        builder.Property(t => t.Name)
            .HasColumnName("name")
            .HasColumnType("character varying(100)")
            .HasMaxLength(100)
            .IsRequired();

        builder.Property(t => t.TokenHash)
            .HasColumnName("token_hash")
            .HasColumnType("character varying(64)")
            .HasMaxLength(64)
            .IsRequired();

        builder.Property(t => t.DisplayPrefix)
            .HasColumnName("display_prefix")
            .HasColumnType("character varying(16)")
            .HasMaxLength(16)
            .IsRequired();

        builder.Property(t => t.AllowWrite)
            .HasColumnName("allow_write")
            .HasColumnType("boolean")
            .IsRequired();

        builder.Property(t => t.ExpiresAt)
            .HasColumnName("expires_at")
            .HasColumnType("timestamp with time zone");

        builder.Property(t => t.LastUsedAt)
            .HasColumnName("last_used_at")
            .HasColumnType("timestamp with time zone");

        builder.Property(t => t.RevokedAt)
            .HasColumnName("revoked_at")
            .HasColumnType("timestamp with time zone");

        builder.Property(t => t.CreatedAt)
            .HasColumnName("created_at")
            .HasColumnType("timestamp with time zone")
            .IsRequired()
            .HasDefaultValueSql("CURRENT_TIMESTAMP");

        builder.Property(t => t.UpdatedAt)
            .HasColumnName("updated_at")
            .HasColumnType("timestamp with time zone")
            .IsRequired()
            .HasDefaultValueSql("CURRENT_TIMESTAMP");

        // Every request an assistant makes is looked up by this
        builder.HasIndex(t => t.TokenHash)
            .IsUnique()
            .HasDatabaseName("ix_mcp_access_tokens_token_hash");

        builder.HasIndex(t => t.TenantId)
            .HasDatabaseName("ix_mcp_access_tokens_tenant_id");

        builder.HasIndex(t => t.UserId)
            .HasDatabaseName("ix_mcp_access_tokens_user_id");

        // A token acts as its member, so it goes with them however they leave
        builder.HasOne(t => t.User)
            .WithMany()
            .HasForeignKey(t => t.UserId)
            .OnDelete(DeleteBehavior.Cascade)
            .HasConstraintName("fk_mcp_access_tokens_user");
    }
}
