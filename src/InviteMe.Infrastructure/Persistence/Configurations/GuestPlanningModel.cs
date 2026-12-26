using InviteMe.Domain.Guests;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace InviteMe.Infrastructure.Persistence.Configurations;

public sealed class GuestPlanningModel :
    IEntityTypeConfiguration<Party>,
    IEntityTypeConfiguration<IdempotencyReceipt>,
    IEntityTypeConfiguration<ReceptionInvitation>,
    IEntityTypeConfiguration<Guest>
{
    public void Configure(EntityTypeBuilder<Party> weddingGuests)
    {
        weddingGuests.ToTable("parties", t =>
            t.HasCheckConstraint("ck_wedding_guest_side", "\"Side\" IN ('BRIDE','GROOM','MUTUAL','UNSPECIFIED')"));
        weddingGuests.HasKey(x => x.Id);
        weddingGuests.HasAlternateKey(x => new { x.WeddingId, x.Id });
        weddingGuests.Property(x => x.ReceptionId).HasColumnName("reception_id").IsRequired(false);
        weddingGuests.Property(x => x.Name).HasMaxLength(150);
        weddingGuests.Property(x => x.RecipientName).HasMaxLength(150).IsRequired();
        weddingGuests.Property(x => x.Honorific).HasMaxLength(50);
        weddingGuests.Property(x => x.Note).HasMaxLength(2000);
        weddingGuests.Property(x => x.InvitationToken).HasMaxLength(64);
        weddingGuests.HasIndex(x => x.InvitationToken).IsUnique().HasFilter("\"InvitationToken\" IS NOT NULL");
        weddingGuests.Property(x => x.Side).HasMaxLength(16).IsRequired();
        weddingGuests.Property(x => x.Group).HasConversion<string>().HasMaxLength(16).IsRequired();
        weddingGuests.Property(x => x.Version).IsConcurrencyToken();
        weddingGuests.HasIndex(x => new { x.WeddingId, x.RecipientName });
        weddingGuests.HasIndex(x => new { x.WeddingId, x.ReceptionId, x.Group }).HasDatabaseName("ix_parties_wedding_reception_group");
        weddingGuests.HasIndex(x => new { x.WeddingId, x.ReceptionId, x.RecipientName }).HasDatabaseName("ix_parties_wedding_reception_name");
        weddingGuests.HasOne<Wedding>().WithMany().HasForeignKey(x => x.WeddingId).OnDelete(DeleteBehavior.Cascade);
        weddingGuests.HasOne<WeddingReception>().WithMany()
            .HasForeignKey(x => new { x.WeddingId, x.ReceptionId })
            .HasPrincipalKey(x => new { x.WeddingId, x.Id })
            .OnDelete(DeleteBehavior.Restrict);
    }

    public void Configure(EntityTypeBuilder<IdempotencyReceipt> imports)
    {
        imports.ToTable("idempotency_receipts"); imports.HasKey(x => x.Id);
        imports.HasIndex(x => new { x.WeddingId, x.Key }).IsUnique();
        imports.Property(x => x.RequestHash).HasMaxLength(64);
        imports.HasOne<Wedding>().WithMany().HasForeignKey(x => x.WeddingId).OnDelete(DeleteBehavior.Cascade);
    }

    public void Configure(EntityTypeBuilder<ReceptionInvitation> guests)
    {
        guests.ToTable("reception_invitations", t =>
            t.HasCheckConstraint("ck_reception_invitations_delivery_preference",
                "delivery_preference IN ('UNASSIGNED','ONLINE','PRINTED','BOTH')"));
        guests.HasKey(x => x.Id);
        guests.Property(x => x.InvitationToken).HasMaxLength(64);
        guests.Property(x => x.GiftTransferCode).HasMaxLength(10);
        guests.Property(x => x.ThankYouIdentityId).HasColumnName("thank_you_identity_id");
        guests.Property(x => x.AutoApprovedExtraCount).HasColumnName("auto_approved_extra_count").HasDefaultValue(0);
        guests.Property(x => x.DeliveryPreference).HasColumnName("delivery_preference").HasMaxLength(16).IsRequired()
            .HasDefaultValue(InvitationDeliveryPreference.Unassigned);
        guests.Property(x => x.PrintedExportedAt).HasColumnName("printed_exported_at");
        guests.Property(x => x.PrintedExportedBy).HasColumnName("printed_exported_by");
        guests.HasIndex(x => x.PrintedExportedBy);
        guests.HasOne<InviteMe.Infrastructure.Identity.ApplicationUser>().WithMany()
            .HasForeignKey(x => x.PrintedExportedBy).OnDelete(DeleteBehavior.SetNull)
            .HasConstraintName("fk_reception_invitations_printed_exported_by");
        guests.Property(x => x.LinkSharedAt).HasColumnName("link_shared_at");
        guests.Property(x => x.LinkSharedBy).HasColumnName("link_shared_by");
        guests.HasIndex(x => x.LinkSharedBy);
        guests.HasOne<InviteMe.Infrastructure.Identity.ApplicationUser>().WithMany()
            .HasForeignKey(x => x.LinkSharedBy).OnDelete(DeleteBehavior.SetNull)
            .HasConstraintName("fk_reception_invitations_link_shared_by");
        guests.Property(x => x.HandDeliveredAt).HasColumnName("hand_delivered_at");
        guests.Property(x => x.HandDeliveredBy).HasColumnName("hand_delivered_by");
        guests.HasIndex(x => x.HandDeliveredBy);
        guests.HasOne<InviteMe.Infrastructure.Identity.ApplicationUser>().WithMany()
            .HasForeignKey(x => x.HandDeliveredBy).OnDelete(DeleteBehavior.SetNull)
            .HasConstraintName("fk_reception_invitations_hand_delivered_by");
        guests.HasIndex(x => new { x.WeddingId, x.ThankYouIdentityId })
            .HasDatabaseName("ix_reception_invitations_thank_you_identity");
        guests.HasIndex(x => x.GiftTransferCode).IsUnique().HasFilter("\"GiftTransferCode\" IS NOT NULL")
            .HasDatabaseName("uq_reception_invitations_gift_transfer_code");
        guests.HasIndex(x => x.InvitationToken).IsUnique().HasFilter("\"InvitationToken\" IS NOT NULL");
        guests.Property(x => x.Version).IsConcurrencyToken();
        guests.HasOne<Wedding>().WithMany().HasForeignKey(x => x.WeddingId).OnDelete(DeleteBehavior.Cascade);
        guests.Property(x => x.PartyId).HasColumnName("WeddingGuestId");
        guests.HasOne(x => x.Party).WithMany().HasForeignKey(x => new { x.WeddingId, x.PartyId }).HasPrincipalKey(x => new { x.WeddingId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        guests.Navigation(x => x.Members).AutoInclude();
        guests.Navigation(x => x.Party).AutoInclude();
    }

    public void Configure(EntityTypeBuilder<Guest> people)
    {
        people.ToTable("guests", t => t.HasCheckConstraint("ck_person_name", "length(trim(\"FullName\")) > 0"));
        people.HasKey(x => x.Id);
        people.HasAlternateKey(x => new { x.WeddingId, x.PartyId, x.Id });
        people.Property(x => x.FullName).HasMaxLength(150).IsRequired();
        people.Property(x => x.Honorific).HasMaxLength(50);
        people.Property(x => x.Phone).HasMaxLength(30);
        people.Property(x => x.Email).HasMaxLength(254);
        people.Property(x => x.Side).HasMaxLength(16).IsRequired();
        people.Property(x => x.Group).HasConversion<string>().HasMaxLength(16).IsRequired();
        people.Property(x => x.Note).HasMaxLength(2000);
        people.Property(x => x.Version).IsConcurrencyToken();
        people.HasOne<Party>().WithMany(p => p.Members).HasForeignKey(x => new { x.WeddingId, x.PartyId }).HasPrincipalKey(x => new { x.WeddingId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        people.HasOne<Wedding>().WithMany().HasForeignKey(x => x.WeddingId).OnDelete(DeleteBehavior.Restrict);
        people.HasIndex(x => new { x.WeddingId, x.PartyId });
        people.HasOne<ReceptionInvitation>().WithMany(i => i.Members).HasForeignKey(x => x.ReceptionInvitationId)
            .OnDelete(DeleteBehavior.SetNull);
        people.Property(x => x.AttendanceStatus).HasMaxLength(16).IsRequired();
        people.Property(x => x.DietaryNote).HasMaxLength(200);
    }
}
