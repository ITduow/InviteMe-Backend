using InviteMe.Domain.Guests;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace InviteMe.Infrastructure.Persistence.Configurations;

public sealed class GuestPlanningModel :
    IEntityTypeConfiguration<WeddingGuest>,
    IEntityTypeConfiguration<PlanningRequestReceipt>,
    IEntityTypeConfiguration<PlanningGuest>, IEntityTypeConfiguration<PlanningParticipant>, IEntityTypeConfiguration<PlanningPlace>
{
    public void Configure(EntityTypeBuilder<WeddingGuest> weddingGuests)
    {
        weddingGuests.ToTable("wedding_guests", t =>
            t.HasCheckConstraint("ck_wedding_guest_side", "\"Side\" IN ('BRIDE','GROOM','MUTUAL','UNSPECIFIED')"));
        weddingGuests.HasKey(x => x.Id);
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
        weddingGuests.HasOne<Wedding>().WithMany().HasForeignKey(x => x.WeddingId).OnDelete(DeleteBehavior.Cascade);
    }

    public void Configure(EntityTypeBuilder<PlanningRequestReceipt> imports)
    {
        imports.ToTable("planning_request_receipts"); imports.HasKey(x => x.Id);
        imports.HasIndex(x => new { x.WeddingId, x.Key }).IsUnique();
        imports.Property(x => x.RequestHash).HasMaxLength(64);
        imports.HasOne<Wedding>().WithMany().HasForeignKey(x => x.WeddingId).OnDelete(DeleteBehavior.Cascade);
    }

    public void Configure(EntityTypeBuilder<PlanningGuest> guests)
    {
        guests.ToTable("planning_guests", t =>
            t.HasCheckConstraint("ck_planning_expected", "\"ExpectedPeople\" BETWEEN 1 AND 500"));
        guests.HasKey(x => x.Id);
        guests.Property(x => x.InvitationToken).HasMaxLength(64);
        guests.Property(x => x.GiftTransferCode).HasMaxLength(10);
        guests.Property(x => x.ThankYouIdentityId).HasColumnName("thank_you_identity_id");
        guests.HasIndex(x => new { x.WeddingId, x.ThankYouIdentityId })
            .HasDatabaseName("ix_planning_guests_thank_you_identity");
        guests.HasIndex(x => x.GiftTransferCode).IsUnique().HasFilter("\"GiftTransferCode\" IS NOT NULL")
            .HasDatabaseName("uq_planning_guests_gift_transfer_code");
        guests.HasIndex(x => x.InvitationToken).IsUnique().HasFilter("\"InvitationToken\" IS NOT NULL");
        guests.Property(x => x.Version).IsConcurrencyToken();
        guests.HasOne<Wedding>().WithMany().HasForeignKey(x => x.WeddingId).OnDelete(DeleteBehavior.Cascade);
        guests.HasOne(x => x.WeddingGuest).WithMany().HasForeignKey(x => x.WeddingGuestId).OnDelete(DeleteBehavior.Cascade);
    }

    public void Configure(EntityTypeBuilder<PlanningParticipant> people)
    {
        people.ToTable("planning_participants"); people.HasKey(x => x.Id);
        people.Property(x => x.FullName).HasMaxLength(150);
        people.HasIndex(x => x.MemberIdentityId).HasFilter("\"MemberIdentityId\" IS NOT NULL");
        people.HasOne<PlanningGuest>().WithMany().HasForeignKey(x => x.GuestId).OnDelete(DeleteBehavior.Cascade);
    }

    public void Configure(EntityTypeBuilder<PlanningPlace> places)
    {
        places.ToTable("planning_places"); places.HasKey(x => x.Id);
        places.HasIndex(x => new { x.GuestId, x.Position }).IsUnique();
        places.HasIndex(x => x.ParticipantId).IsUnique();
        places.HasOne<PlanningGuest>().WithMany().HasForeignKey(x => x.GuestId).OnDelete(DeleteBehavior.Cascade);
        places.HasOne<PlanningParticipant>().WithMany().HasForeignKey(x => x.ParticipantId).OnDelete(DeleteBehavior.Restrict);
    }
}
