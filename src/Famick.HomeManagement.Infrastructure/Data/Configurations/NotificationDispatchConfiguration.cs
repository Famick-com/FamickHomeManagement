using Famick.HomeManagement.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Famick.HomeManagement.Infrastructure.Data.Configurations;

public class NotificationDispatchConfiguration : IEntityTypeConfiguration<NotificationDispatch>
{
    public void Configure(EntityTypeBuilder<NotificationDispatch> builder)
    {
        builder.ToTable("notification_dispatches");

        builder.HasKey(d => d.Id);

        builder.Property(d => d.TenantId)
            .IsRequired();

        builder.HasIndex(d => d.TenantId);

        builder.Property(d => d.UserId)
            .IsRequired();

        builder.Property(d => d.Type)
            .IsRequired()
            .HasConversion<string>()
            .HasMaxLength(50);

        builder.Property(d => d.DedupeKey)
            .IsRequired()
            .HasMaxLength(300);

        builder.Property(d => d.ContentHash)
            .HasMaxLength(64);

        builder.Property(d => d.SentAtUtc)
            .IsRequired();

        builder.Property(d => d.CreatedAt)
            .IsRequired()
            .HasDefaultValueSql("CURRENT_TIMESTAMP");

        builder.HasIndex(d => new { d.UserId, d.Type, d.DedupeKey })
            .IsUnique()
            .HasDatabaseName("ux_notification_dispatches_user_type_key");

        builder.HasIndex(d => d.SentAtUtc)
            .HasDatabaseName("ix_notification_dispatches_sent_at");

        builder.HasOne<User>()
            .WithMany()
            .HasForeignKey(d => d.UserId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
