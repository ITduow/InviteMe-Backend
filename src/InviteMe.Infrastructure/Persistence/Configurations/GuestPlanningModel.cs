using InviteMe.Domain.Guests;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace InviteMe.Infrastructure.Persistence.Configurations;

public sealed class GuestPlanningModel :
    IEntityTypeConfiguration<IdempotencyReceipt>,
    IEntityTypeConfiguration<ReceptionInvitation>,
    IEntityTypeConfiguration<Guest>
{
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
        {
            t.HasCheckConstraint("ck_reception_invitations_delivery_preference",
                "delivery_preference IN ('UNASSIGNED','ONLINE','PRINTED','BOTH')");
            t.HasCheckConstraint("ck_reception_invitations_additional_guest_limit_override",
                "additional_guest_limit_override IS NULL OR additional_guest_limit_override BETWEEN 0 AND 9");
        });
        guests.HasKey(x => x.Id);
        guests.HasAlternateKey(x => new { x.WeddingId, x.Id });
        guests.Property(x => x.PartyName).HasColumnName("party_name").HasMaxLength(150);
        guests.Property(x => x.InvitationToken).HasMaxLength(64);
        guests.Property(x => x.GiftTransferCode).HasMaxLength(10);
        guests.Property(x => x.ThankYouIdentityId).HasColumnName("thank_you_identity_id");
        guests.Property(x => x.AdditionalGuestLimitOverride).HasColumnName("additional_guest_limit_override");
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
        guests.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("NOW()");
        guests.Property(x => x.UpdatedAt).HasColumnName("updated_at").HasDefaultValueSql("NOW()");
        guests.HasOne<Wedding>().WithMany().HasForeignKey(x => x.WeddingId).OnDelete(DeleteBehavior.Cascade);
        guests.Navigation(x => x.Members).AutoInclude();
    }

    public void Configure(EntityTypeBuilder<Guest> people)
    {
        people.ToTable("guests", t =>
        {
            t.HasCheckConstraint("ck_person_name", "length(trim(\"FullName\")) > 0");
            t.HasCheckConstraint("ck_guests_origin", "origin IN ('HOST_INVITED','GUEST_PLUS_ONE','HOST_APPROVED_EXTRA','WALK_IN')");
        });
        people.HasKey(x => x.Id);
        people.HasAlternateKey(x => new { x.WeddingId, x.ReceptionInvitationId, x.Id });
        people.Property(x => x.Origin).HasColumnName("origin").HasMaxLength(32).IsRequired()
            .HasDefaultValue(GuestOrigin.HostInvited);
        people.Property(x => x.FullName).HasMaxLength(150).IsRequired();
        people.Property(x => x.Honorific).HasMaxLength(50);
        people.Property(x => x.Phone).HasMaxLength(30);
        people.Property(x => x.Email).HasMaxLength(254);
        people.Property(x => x.Side).HasMaxLength(16).IsRequired();
        people.Property(x => x.Group).HasConversion<string>().HasMaxLength(16).IsRequired();
        people.Property(x => x.Note).HasMaxLength(2000);
        people.Property(x => x.Version).IsConcurrencyToken();
        people.HasOne<ReceptionInvitation>().WithMany(i => i.Members)
            .HasForeignKey(x => new { x.WeddingId, x.ReceptionInvitationId })
            .HasPrincipalKey(x => new { x.WeddingId, x.Id })
            .OnDelete(DeleteBehavior.Restrict);
        people.HasOne<Wedding>().WithMany().HasForeignKey(x => x.WeddingId).OnDelete(DeleteBehavior.Restrict);
        people.HasIndex(x => new { x.WeddingId, x.ReceptionInvitationId });
        people.Property(x => x.AttendanceStatus).HasMaxLength(16).IsRequired();
        people.Property(x => x.DietaryNote).HasMaxLength(200);
    }
}
