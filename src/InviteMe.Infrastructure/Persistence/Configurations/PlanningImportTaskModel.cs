using InviteMe.Domain.Guests;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace InviteMe.Infrastructure.Persistence.Configurations;
public sealed class PlanningImportTaskModel : IEntityTypeConfiguration<GuestImportTask>
{
    public void Configure(EntityTypeBuilder<GuestImportTask> b)
    {
        b.ToTable("planning_import_tasks", "inviteme"); b.HasKey(x => x.Id);
        b.Property(x => x.ReceptionInvitationId).HasColumnName("GuestId");
        b.Property(x => x.PartyId).HasColumnName("WeddingGuestId");
        b.Property(x => x.Kind).HasMaxLength(40); b.Property(x => x.Reason).HasMaxLength(2000);
        b.HasIndex(x => new { x.WeddingId, x.ResolvedAt });
        b.HasIndex(x => new { x.ImportId, x.ReceptionInvitationId, x.Kind }).IsUnique().HasFilter("\"GuestId\" IS NOT NULL");
        b.HasIndex(x => new { x.ImportId, x.PartyId, x.Kind }).IsUnique().HasFilter("\"WeddingGuestId\" IS NOT NULL");
        b.HasOne<ReceptionInvitation>().WithMany().HasForeignKey(x => x.ReceptionInvitationId).OnDelete(DeleteBehavior.Cascade);
        b.HasOne<Party>().WithMany().HasForeignKey(x => x.PartyId).OnDelete(DeleteBehavior.Cascade);
        b.HasOne<IdempotencyReceipt>().WithMany().HasForeignKey(x => x.ImportId).OnDelete(DeleteBehavior.Cascade);
    }
}
