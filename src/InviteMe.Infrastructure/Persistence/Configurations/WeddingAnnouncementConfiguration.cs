using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace InviteMe.Infrastructure.Persistence.Configurations;

public sealed class WeddingAnnouncementConfiguration : IEntityTypeConfiguration<WeddingAnnouncement>
{
    public void Configure(EntityTypeBuilder<WeddingAnnouncement> builder)
    {
        builder.ToTable("wedding_announcements");
        builder.HasKey(x => x.WeddingId);
        builder.Property(x => x.WeddingId).HasColumnName("wedding_id");
        builder.Property(x => x.Status).HasColumnName("status").HasConversion<string>().HasMaxLength(20).IsRequired();
        builder.Property(x => x.TemplateKey).HasColumnName("template_key").HasMaxLength(60).IsRequired();
        builder.Property(x => x.DraftJson).HasColumnName("draft_json").HasColumnType("jsonb").IsRequired();
        builder.Property(x => x.PublishedSnapshotJson).HasColumnName("published_snapshot_json").HasColumnType("jsonb");
        builder.Property(x => x.Version).HasColumnName("version").IsRequired();
        builder.Property(x => x.PublishedAt).HasColumnName("published_at");
        builder.Property(x => x.AdminLockedAt).HasColumnName("admin_locked_at");
        builder.Property(x => x.AdminLockedBy).HasColumnName("admin_locked_by");
        builder.Property(x => x.AdminLockReason).HasColumnName("admin_lock_reason").HasMaxLength(300);
        builder.Property(x => x.CreatedAt).HasColumnName("created_at").IsRequired();
        builder.Property(x => x.UpdatedAt).HasColumnName("updated_at").IsRequired();
        builder.HasOne<Wedding>().WithOne().HasForeignKey<WeddingAnnouncement>(x => x.WeddingId).OnDelete(DeleteBehavior.Cascade);
    }
}
