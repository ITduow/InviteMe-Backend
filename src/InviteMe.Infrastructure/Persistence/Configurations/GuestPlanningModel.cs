using InviteMe.Domain.Guests;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace InviteMe.Infrastructure.Persistence.Configurations;

public sealed class GuestPlanningModel :
    IEntityTypeConfiguration<Party>,
    IEntityTypeConfiguration<IdempotencyReceipt>,
    IEntityTypeConfiguration<ReceptionInvitation>,
    IEntityTypeConfiguration<Guest>,
    IEntityTypeConfiguration<InvitationSlot>,
    IEntityTypeConfiguration<LegacyPartyInvitationLink>,
    IEntityTypeConfiguration<PartyMigrationReconciliation>
{
    public void Configure(EntityTypeBuilder<Party> weddingGuests)
    {
        weddingGuests.ToTable("parties", t =>
            t.HasCheckConstraint("ck_wedding_guest_side", "\"Side\" IN ('BRIDE','GROOM','MUTUAL','UNSPECIFIED')"));
        weddingGuests.HasKey(x => x.Id);
        weddingGuests.HasAlternateKey(x => new { x.WeddingId, x.Id });
        weddingGuests.Property(x => x.ReceptionId).HasColumnName("reception_id").IsRequired(false);
        weddingGuests.Property(x => x.RecipientName).HasMaxLength(150).IsRequired();
        weddingGuests.Property(x => x.Honorific).HasMaxLength(50);
        weddingGuests.Property(x => x.Phone).HasMaxLength(30);
        weddingGuests.Property(x => x.Email).HasMaxLength(254);
        weddingGuests.Property(x => x.Note).HasMaxLength(2000);
        weddingGuests.Property(x => x.InvitationToken).HasMaxLength(64);
        weddingGuests.HasIndex(x => x.InvitationToken).IsUnique().HasFilter("\"InvitationToken\" IS NOT NULL");
        weddingGuests.Property(x => x.Side).HasMaxLength(16).IsRequired();
        weddingGuests.Property(x => x.Group).HasConversion<string>().HasMaxLength(16).IsRequired();
        weddingGuests.Property(x => x.Version).IsConcurrencyToken();
        weddingGuests.HasIndex(x => new { x.WeddingId, x.RecipientName });
        weddingGuests.HasIndex(x => new { x.WeddingId, x.Phone }).HasFilter("\"Phone\" IS NOT NULL");
        weddingGuests.HasIndex(x => new { x.WeddingId, x.Email }).HasFilter("\"Email\" IS NOT NULL");
        weddingGuests.HasIndex(x => new { x.WeddingId, x.ReceptionId, x.Group }).HasDatabaseName("ix_parties_wedding_reception_group");
        weddingGuests.HasIndex(x => new { x.WeddingId, x.ReceptionId, x.RecipientName }).HasDatabaseName("ix_parties_wedding_reception_name");
        weddingGuests.HasIndex(x => new { x.WeddingId, x.ReceptionId, x.Phone }).HasFilter("\"Phone\" IS NOT NULL").HasDatabaseName("ix_parties_wedding_reception_phone");
        weddingGuests.HasIndex(x => new { x.WeddingId, x.ReceptionId, x.Email }).HasFilter("\"Email\" IS NOT NULL").HasDatabaseName("ix_parties_wedding_reception_email");
        weddingGuests.HasOne<Wedding>().WithMany().HasForeignKey(x => x.WeddingId).OnDelete(DeleteBehavior.Cascade);
        weddingGuests.HasOne<WeddingReception>().WithMany()
            .HasForeignKey(x => new { x.WeddingId, x.ReceptionId })
            .HasPrincipalKey(x => new { x.WeddingId, x.Id })
            .OnDelete(DeleteBehavior.Restrict);
    }

    public void Configure(EntityTypeBuilder<LegacyPartyInvitationLink> links)
    {
        links.ToTable("legacy_party_invitation_links");
        links.HasKey(x => x.Id);
        links.Property(x => x.Token).HasColumnName("token").HasMaxLength(64).IsRequired();
        links.Property(x => x.WeddingId).HasColumnName("wedding_id");
        links.Property(x => x.OriginalPartyId).HasColumnName("original_party_id");
        links.Property(x => x.ReceptionInvitationId).HasColumnName("reception_invitation_id");
        links.Property(x => x.LocalPartyId).HasColumnName("local_party_id");
        links.Property(x => x.GuestIdMapJson).HasColumnName("guest_id_map_json").HasColumnType("jsonb").IsRequired();
        links.Property(x => x.CreatedAt).HasColumnName("created_at");
        links.HasIndex(x => x.Token).HasDatabaseName("ix_legacy_party_links_token");
        links.HasIndex(x => new { x.Token, x.ReceptionInvitationId }).IsUnique().HasDatabaseName("uq_legacy_party_links_token_invitation");
        links.HasIndex(x => new { x.WeddingId, x.LocalPartyId }).HasDatabaseName("ix_legacy_party_links_wedding_party");
        links.HasOne<Wedding>().WithMany().HasForeignKey(x => x.WeddingId).OnDelete(DeleteBehavior.Cascade);
        links.HasOne<ReceptionInvitation>().WithMany().HasForeignKey(x => x.ReceptionInvitationId).OnDelete(DeleteBehavior.Cascade);
        links.HasOne<Party>().WithMany().HasForeignKey(x => new { x.WeddingId, x.LocalPartyId }).HasPrincipalKey(x => new { x.WeddingId, x.Id }).OnDelete(DeleteBehavior.Cascade);
    }

    public void Configure(EntityTypeBuilder<PartyMigrationReconciliation> reconciliations)
    {
        reconciliations.ToTable("party_migration_reconciliations");
        reconciliations.HasKey(x => x.Id);
        reconciliations.Property(x => x.WeddingId).HasColumnName("wedding_id");
        reconciliations.Property(x => x.OriginalPartyId).HasColumnName("original_party_id");
        reconciliations.Property(x => x.LocalPartyId).HasColumnName("local_party_id");
        reconciliations.Property(x => x.ReceptionId).HasColumnName("reception_id");
        reconciliations.Property(x => x.ReceptionInvitationId).HasColumnName("reception_invitation_id");
        reconciliations.Property(x => x.Kind).HasColumnName("kind").HasMaxLength(48).IsRequired();
        reconciliations.Property(x => x.DetailsJson).HasColumnName("details_json").HasColumnType("jsonb").IsRequired();
        reconciliations.Property(x => x.CreatedAt).HasColumnName("created_at");
        reconciliations.HasIndex(x => new { x.WeddingId, x.Kind }).HasDatabaseName("ix_party_migration_reconciliations_wedding_kind");
        reconciliations.HasOne<Wedding>().WithMany().HasForeignKey(x => x.WeddingId).OnDelete(DeleteBehavior.Cascade);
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
        guests.ToTable("reception_invitations");
        guests.HasKey(x => x.Id);
        guests.Property(x => x.InvitationToken).HasMaxLength(64);
        guests.Property(x => x.GiftTransferCode).HasMaxLength(10);
        guests.Property(x => x.ThankYouIdentityId).HasColumnName("thank_you_identity_id");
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
        guests.HasMany(x => x.Slots).WithOne().HasForeignKey(x => new { x.WeddingId, x.PartyId, x.InvitationId }).HasPrincipalKey(x => new { x.WeddingId, x.PartyId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        guests.Navigation(x => x.Slots).AutoInclude();
        guests.Navigation(x => x.Party).AutoInclude();
    }

    public void Configure(EntityTypeBuilder<Guest> people)
    {
        people.ToTable("guests", t => t.HasCheckConstraint("ck_person_name", "length(trim(\"FullName\")) > 0"));
        people.HasKey(x => x.Id);
        people.HasAlternateKey(x => new { x.WeddingId, x.PartyId, x.Id });
        people.Property(x => x.FullName).HasMaxLength(150).IsRequired();
        people.Property(x => x.Phone).HasMaxLength(30);
        people.Property(x => x.Email).HasMaxLength(254);
        people.Property(x => x.Version).IsConcurrencyToken();
        people.HasOne<Party>().WithMany().HasForeignKey(x => new { x.WeddingId, x.PartyId }).HasPrincipalKey(x => new { x.WeddingId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        people.HasOne<Wedding>().WithMany().HasForeignKey(x => x.WeddingId).OnDelete(DeleteBehavior.Restrict);
        people.HasIndex(x => new { x.WeddingId, x.PartyId });
    }

    public void Configure(EntityTypeBuilder<InvitationSlot> slots)
    {
        slots.ToTable("invitation_slots", t =>
        {
            t.HasCheckConstraint("ck_slot_position", "\"Position\" > 0");
            t.HasCheckConstraint("ck_slot_registration", "\"ParticipantId\" IS NULL OR \"ParticipantId\" = \"Id\"");
            t.HasCheckConstraint("ck_slot_attendance", "\"AttendanceStatus\" IN ('PENDING','ATTENDING','DECLINED','MAYBE')");
        });
        slots.HasKey(x => x.Id);
        slots.Property(x => x.InvitationId).HasColumnName("InvitationId");
        slots.Property(x => x.GuestId).HasColumnName("PersonGuestId");
        slots.Property(x => x.DisplayLabel).HasMaxLength(150);
        slots.HasIndex(x => new { x.InvitationId, x.Position }).IsUnique().HasFilter("\"ArchivedAt\" IS NULL");
        slots.HasIndex(x => new { x.InvitationId, x.GuestId }).IsUnique().HasFilter("\"ArchivedAt\" IS NULL AND \"PersonGuestId\" IS NOT NULL")
            .HasDatabaseName("IX_invitation_slots_InvitationId_PersonGuestId");
        slots.HasIndex(x => x.LegacyParticipantId).IsUnique().HasFilter("\"LegacyParticipantId\" IS NOT NULL");
        slots.HasIndex(x => new { x.WeddingId, x.ReceptionId, x.GuestId }).IsUnique()
            .HasFilter("\"ArchivedAt\" IS NULL AND \"PersonGuestId\" IS NOT NULL")
            .HasDatabaseName("IX_invitation_slots_WeddingId_ReceptionId_PersonGuestId");
        slots.HasOne(x => x.Guest).WithMany().HasForeignKey(x => new { x.WeddingId, x.PartyId, x.GuestId })
            .HasPrincipalKey(x => new { x.WeddingId, x.PartyId, x.Id }).OnDelete(DeleteBehavior.Restrict)
            .HasConstraintName("FK_invitation_slots_guests_WeddingId_PartyId_PersonGuestId");
        slots.Navigation(x => x.Guest).AutoInclude();
        slots.HasQueryFilter(x => x.ArchivedAt == null);
    }
}
