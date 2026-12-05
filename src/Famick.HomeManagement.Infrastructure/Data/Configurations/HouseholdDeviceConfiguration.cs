using Famick.HomeManagement.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Famick.HomeManagement.Infrastructure.Data.Configurations;

public class HouseholdDeviceConfiguration : IEntityTypeConfiguration<HouseholdDevice>
{
    public void Configure(EntityTypeBuilder<HouseholdDevice> builder)
    {
        builder.ToTable("household_devices");

        builder.HasKey(d => d.Id);

        builder.Property(d => d.Id)
            .HasColumnName("id")
            .HasColumnType("uuid")
            .IsRequired();

        builder.Property(d => d.TenantId)
            .HasColumnName("tenant_id")
            .HasColumnType("uuid")
            .IsRequired();

        builder.Property(d => d.Name)
            .HasColumnName("name")
            .HasColumnType("character varying(100)")
            .HasMaxLength(100)
            .IsRequired();

        builder.Property(d => d.TokenHash)
            .HasColumnName("token_hash")
            .HasColumnType("character varying(64)")
            .HasMaxLength(64)
            .IsRequired();

        builder.Property(d => d.ApprovedByUserId)
            .HasColumnName("approved_by_user_id")
            .HasColumnType("uuid");

        builder.Property(d => d.LastUsedAt)
            .HasColumnName("last_used_at")
            .HasColumnType("timestamp with time zone");

        builder.Property(d => d.CreatedAt)
            .HasColumnName("created_at")
            .HasColumnType("timestamp with time zone")
            .IsRequired()
            .HasDefaultValueSql("CURRENT_TIMESTAMP");

        builder.Property(d => d.UpdatedAt)
            .HasColumnName("updated_at")
            .HasColumnType("timestamp with time zone")
            .IsRequired()
            .HasDefaultValueSql("CURRENT_TIMESTAMP");

        // Every request a device makes is looked up by this
        builder.HasIndex(d => d.TokenHash)
            .IsUnique()
            .HasDatabaseName("ix_household_devices_token_hash");

        builder.HasIndex(d => d.TenantId)
            .HasDatabaseName("ix_household_devices_tenant_id");

        // A member's devices are removed when they leave (HouseholdMemberDeparture), and a device
        // whose approver is gone is refused anyway; SetNull only keeps a delete from failing here
        builder.HasOne(d => d.ApprovedByUser)
            .WithMany()
            .HasForeignKey(d => d.ApprovedByUserId)
            .OnDelete(DeleteBehavior.SetNull)
            .HasConstraintName("fk_household_devices_approved_by_user");
    }
}
