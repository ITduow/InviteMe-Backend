using InviteMe.Domain.CheckIn;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace InviteMe.Infrastructure.Persistence.Configurations;

public sealed class ReceptionArrivalConfiguration : IEntityTypeConfiguration<ReceptionArrivalRecord>
{
    public void Configure(EntityTypeBuilder<ReceptionArrivalRecord> b)
    {
        b.ToTable("reception_arrival_records", t =>
        {
            t.HasCheckConstraint("ck_arrival_people", "\"PeopleCount\" BETWEEN 1 AND 50");
            t.HasCheckConstraint("ck_arrival_status", "\"Status\" IN ('WAITING','OFFICIAL','NOT_ADMITTED','EXCEPTION_ENTRY')");
            t.HasCheckConstraint("ck_arrival_exception", "\"Status\" <> 'EXCEPTION_ENTRY' OR (\"DecidedBy\" IS NOT NULL AND \"DecidedAt\" IS NOT NULL AND \"Note\" IS NOT NULL AND length(trim(\"Note\")) > 0)");
            t.HasCheckConstraint("ck_arrival_official", "\"Status\" <> 'OFFICIAL' OR (\"LinkedReceptionInvitationId\" IS NOT NULL AND cardinality(\"OfficialGuestIds\") = \"PeopleCount\")");
        });
        b.HasKey(x => x.Id);
        b.HasIndex(x => x.TableId);
        b.HasOne<InviteMe.Domain.Seating.SeatingTable>().WithMany().HasForeignKey(x => x.TableId).OnDelete(DeleteBehavior.Restrict);
        b.Property(x => x.GuestName).HasMaxLength(150);
        b.Property(x => x.Note).HasMaxLength(2000);
        b.Property(x => x.Status).HasMaxLength(20);
        b.Property(x => x.Version).IsConcurrencyToken();
        b.HasIndex(x => new { x.WeddingId, x.ReceptionId, x.ArrivedAt });
        b.HasOne<Wedding>().WithMany().HasForeignKey(x => x.WeddingId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<WeddingReception>().WithMany().HasForeignKey(x => new { x.WeddingId, x.ReceptionId })
            .HasPrincipalKey(x => new { x.WeddingId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<ReceptionInvitation>().WithMany().HasForeignKey(x => x.LinkedReceptionInvitationId).OnDelete(DeleteBehavior.SetNull);
    }
}
