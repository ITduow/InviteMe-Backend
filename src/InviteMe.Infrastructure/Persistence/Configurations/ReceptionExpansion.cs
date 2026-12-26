using InviteMe.Domain.CheckIn;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Invitations;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.Seating;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace InviteMe.Infrastructure.Persistence.Configurations;

internal static class ReceptionExpansion
{
    public static void Configure(ModelBuilder model)
    {
        var reception = model.Entity<WeddingReception>();
        reception.Property(r => r.DefaultPartySlots).HasDefaultValue(1).ValueGeneratedNever();
        reception.Property(r => r.AllowExtraSlotRequests).HasDefaultValue(true).ValueGeneratedNever();
        reception.Property(r => r.NotifyOnReceptionStart).HasDefaultValue(true).ValueGeneratedNever();
        reception.Property(r => r.NotifyOnVipArrival).HasDefaultValue(true).ValueGeneratedNever();
        reception.Property(r => r.NotifyOnCheckInExceptions).HasDefaultValue(true).ValueGeneratedNever();
        reception.Ignore(r => r.EffectiveInvitationTitle);
        reception.ToTable("wedding_receptions", t =>
        {
            t.HasCheckConstraint("ck_reception_name", "length(btrim(\"Name\")) > 0 AND length(\"Name\") <= 120");
            t.HasCheckConstraint("ck_reception_welcome", "\"WelcomeAt\" IS NULL OR \"StartsAt\" IS NULL OR \"WelcomeAt\" <= \"StartsAt\"");
            t.HasCheckConstraint("ck_reception_rsvp_window", "\"RsvpOpensAt\" IS NULL OR \"RsvpDeadline\" IS NULL OR \"RsvpOpensAt\" < \"RsvpDeadline\"");
            t.HasCheckConstraint("ck_reception_status", "\"Status\" IN ('ACTIVE','DELETING','FINALIZED')");
            t.HasCheckConstraint("ck_reception_capacity", "\"MaxCapacity\" IS NULL OR \"MaxCapacity\" > 0");
            t.HasCheckConstraint("ck_reception_dates", "(\"EndsAt\" IS NULL OR (\"StartsAt\" IS NOT NULL AND \"EndsAt\" > \"StartsAt\")) AND (\"RsvpDeadline\" IS NULL OR \"StartsAt\" IS NULL OR \"RsvpDeadline\" <= \"StartsAt\")");
        });
        reception.HasKey(x => x.Id);
        reception.HasAlternateKey(x => new { x.WeddingId, x.Id });
        reception.HasIndex(x => new { x.WeddingId, x.Status, x.StartsAt });
        reception.Property(x => x.Name).IsRequired().HasMaxLength(LegacyReceptionLabel.MaxNameLength);
        reception.Property(x => x.InvitationTitle).HasMaxLength(LegacyReceptionLabel.MaxInvitationTitleLength);
        reception.Property(x => x.MapUrl).HasMaxLength(LegacyReceptionLabel.MaxMapUrlLength);
        reception.Property(x => x.Status).HasConversion<string>().HasMaxLength(16);
        reception.Property(x => x.Timezone).HasMaxLength(100);
        reception.Property(x => x.VenueName).HasMaxLength(200);
        reception.Property(x => x.VenueAddress).HasMaxLength(2000);
        reception.Property(x => x.Version).IsConcurrencyToken();
        reception.HasOne<Wedding>().WithMany().HasForeignKey(x => x.WeddingId).OnDelete(DeleteBehavior.Restrict);

        var policy = model.Entity<ReceptionRsvpPolicy>();
        policy.ToTable("reception_rsvp_policies", table => table.HasCheckConstraint("ck_reception_rsvp_policy",
            "\"PlusOneLimit\" BETWEEN 0 AND 20 AND \"AutoApproveExtraLimit\" BETWEEN 0 AND 20 AND \"RsvpCheckInPolicy\" IN ('REQUIRED','OPTIONAL')"));
        policy.HasKey(x => x.ReceptionId);
        policy.Property(x => x.AutoApproveExtraLimit).HasDefaultValue(0);
        policy.Property(x => x.Version).IsConcurrencyToken();
        policy.Property(x => x.RsvpCheckInPolicy).HasMaxLength(16);
        policy.HasOne<WeddingReception>().WithMany().HasForeignKey(x => new { x.WeddingId, x.ReceptionId })
            .HasPrincipalKey(x => new { x.WeddingId, x.Id }).OnDelete(DeleteBehavior.Restrict);

        var invitation = model.Entity<ReceptionInvitationDesign>();
        invitation.ToTable("wedding_reception_invitations", t =>
        {
            t.HasCheckConstraint("ck_reception_invitation_publication",
                "(\"Status\" = 'DRAFT' AND \"PublishedSnapshotJson\" IS NULL) OR (\"Status\" = 'PUBLISHED' AND \"PublishedSnapshotJson\" IS NOT NULL)");
            t.HasCheckConstraint("ck_reception_invitation_design_mode",
                "\"DesignMode\" IN ('SHARED','CUSTOM')");
        });
        invitation.HasKey(x => x.ReceptionId);
        invitation.Property(x => x.DesignMode).IsRequired().HasMaxLength(16).HasDefaultValue(ReceptionInvitationDesign.ModeShared);
        invitation.Property(x => x.Status).HasConversion<string>().HasMaxLength(16);
        invitation.Property(x => x.Version).IsConcurrencyToken();
        invitation.Property(x => x.DraftDocumentJson).HasColumnType("jsonb");
        invitation.Property(x => x.PublishedSnapshotJson).HasColumnType("jsonb");
        invitation.Property(x => x.SharedPublishedSnapshotJson).HasColumnType("jsonb");
        invitation.Property(x => x.PinnedSharedVersion);
        invitation.Property(x => x.MessageDraftJson).HasColumnType("jsonb");
        invitation.Property(x => x.WordingPresetsJson).HasColumnType("jsonb");
        invitation.HasOne<WeddingReception>().WithMany().HasForeignKey(x => new { x.WeddingId, x.ReceptionId })
            .HasPrincipalKey(x => new { x.WeddingId, x.Id }).OnDelete(DeleteBehavior.Restrict);

        var print = model.Entity<ReceptionPrintDesign>();
        print.ToTable("reception_print_designs", t =>
        {
            t.HasCheckConstraint("ck_reception_print_design_type", "\"CardType\" IN ('FLAT','BIFOLD','TRIFOLD')");
            t.HasCheckConstraint("ck_reception_print_design_finalized", "(\"FinalizedJson\" IS NULL) = (\"FinalizedAt\" IS NULL) AND (NOT \"IsActive\" OR \"FinalizedJson\" IS NOT NULL)");
        });
        print.HasKey(x => x.Id);
        print.Property(x => x.CardType).IsRequired().HasMaxLength(16);
        print.Property(x => x.Size).IsRequired().HasMaxLength(16);
        print.Property(x => x.DraftJson).IsRequired().HasColumnType("jsonb");
        print.Property(x => x.FinalizedJson).HasColumnType("jsonb");
        print.Property(x => x.FinalizedFactsJson).HasColumnType("jsonb");
        print.Property(x => x.Version).IsConcurrencyToken();
        print.HasIndex(x => new { x.ReceptionId, x.CardType, x.Size }).IsUnique().HasDatabaseName("uq_reception_print_designs_format");
        print.HasIndex(x => x.ReceptionId).IsUnique().HasFilter("\"IsActive\"").HasDatabaseName("uq_reception_print_designs_active");
        print.HasOne<WeddingReception>().WithMany().HasForeignKey(x => new { x.WeddingId, x.ReceptionId })
            .HasPrincipalKey(x => new { x.WeddingId, x.Id }).OnDelete(DeleteBehavior.Restrict);

        var printed = model.Entity<PrintedCardRecord>();
        printed.ToTable("printed_card_records");
        printed.HasKey(x => x.ReceptionInvitationId);
        printed.Property(x => x.RecipientName).IsRequired().HasMaxLength(150);
        printed.Property(x => x.Honorific).HasMaxLength(100);
        printed.Property(x => x.TokenDigest).IsRequired().HasMaxLength(64);
        printed.HasIndex(x => new { x.WeddingId, x.ReceptionId });
        printed.HasOne<ReceptionInvitation>().WithOne().HasForeignKey<PrintedCardRecord>(x => x.ReceptionInvitationId).OnDelete(DeleteBehavior.Cascade);

        // Nullable shadow fields leave legacy entities, keys, public contracts and writers unchanged.
        // Legacy NULL ownership and keys remain; the approved workflow skips old-data migration.
        Scope<ReceptionInvitation>(model); Scope<IdempotencyReceipt>(model); Scope<GuestImportTask>(model);
        model.Entity<ReceptionInvitation>(b =>
        {
            b.HasIndex("PartyId", "ReceptionId").IsUnique()
                .HasFilter("\"ArchivedAt\" IS NULL AND reception_id IS NOT NULL")
                .HasDatabaseName("uq_planning_guests_wedding_guest_reception");
            b.HasIndex("PartyId").IsUnique()
                .HasFilter("\"ArchivedAt\" IS NULL AND reception_id IS NOT NULL")
                .HasDatabaseName("uq_reception_invitations_active_party");
        });
        Scope<SeatingTable>(model); Scope<SeatingPlan>(model);
        model.Entity<SeatingPlan>(b =>
        {
            b.HasIndex(x => x.WeddingId).IsUnique().HasFilter("reception_id IS NULL");
            b.HasIndex("WeddingId", "ReceptionId").IsUnique().HasFilter("reception_id IS NOT NULL");
        });
        model.Entity<SeatingTable>(b =>
        {
            b.HasIndex(x => new { x.WeddingId, x.Side, x.Row, x.Column }).IsUnique().HasFilter("reception_id IS NULL");
            b.HasIndex("WeddingId", "ReceptionId", nameof(SeatingTable.Side), nameof(SeatingTable.Row), nameof(SeatingTable.Column))
                .IsUnique().HasFilter("reception_id IS NOT NULL");
        });
        Scope<RsvpResponse>(model); Scope<WeddingRsvpSettings>(model); Scope<RsvpChangeRequest>(model);
        Scope<InvitationRsvpLock>(model); Scope<RsvpReminder>(model); Scope<GuestCheckIn>(model);
        Scope<InvitationDraft>(model); Scope<InvitationSendBatch>(model); Scope<InvitationSendJob>(model);
        Scope<InvitationWordingSettings>(model);

        var operation = model.Entity<ReceptionDeletionOperation>();
        var dispatch = model.Entity<ReceptionDispatch>();
        dispatch.ToTable("reception_dispatches"); dispatch.HasKey(x => new { x.JobId, x.Kind });
        dispatch.Property(x => x.Kind).HasMaxLength(16); dispatch.Property(x => x.Resolution).HasMaxLength(32);
        dispatch.Property(x => x.ProofDigest).HasMaxLength(64);
        dispatch.HasIndex(x => new { x.WeddingId, x.ReceptionId });
        dispatch.HasOne<Wedding>().WithMany().HasForeignKey(x => x.WeddingId).OnDelete(DeleteBehavior.Restrict);
        var receipt = model.Entity<ReceptionDispatchReceipt>();
        receipt.ToTable("reception_dispatch_receipts"); receipt.HasKey(x => x.AttemptId);
        receipt.Property(x => x.Kind).HasMaxLength(16); receipt.Property(x => x.RecipientCorrelation).HasMaxLength(64);
        receipt.Property(x => x.ProviderName).HasMaxLength(20); receipt.Property(x => x.ProviderMessageId).HasMaxLength(255);
        receipt.Property(x => x.Status).HasMaxLength(32);
        receipt.HasIndex(x => new { x.JobId, x.LeaseId });
        receipt.HasIndex(x => new { x.ProviderName, x.ProviderMessageId }).IsUnique()
            .HasFilter("\"ProviderName\" = 'TEXTBEE' AND \"ProviderMessageId\" IS NOT NULL");
        receipt.HasOne<Wedding>().WithMany().HasForeignKey(x => x.WeddingId).OnDelete(DeleteBehavior.Restrict);
        var round = model.Entity<RetainedReminderRound>();
        round.ToTable("retained_reminder_rounds"); round.HasKey(x => new { x.WeddingId, x.CreatedAt });
        round.HasOne<Wedding>().WithMany().HasForeignKey(x => x.WeddingId).OnDelete(DeleteBehavior.Restrict);
        operation.ToTable("reception_deletion_operations", t =>
        {
            t.HasCheckConstraint("ck_reception_deletion_stage", "\"Stage\" IN ('REQUESTED','DRAINING','AWAITING_RECONCILIATION','PURGE_RETRY','CLEANUP_PENDING','NEEDS_REVIEW','COMPLETED')");
            t.HasCheckConstraint("ck_reception_deletion_completed", "(\"Stage\" = 'COMPLETED') = (\"CompletedAt\" IS NOT NULL)");
        });
        operation.HasKey(x => x.Id);
        operation.HasIndex(x => new { x.WeddingId, x.IdempotencyKey }).IsUnique();
        operation.Property(x => x.IdempotencyKey).HasMaxLength(100);
        operation.Property(x => x.RequestHash).HasMaxLength(64);
        operation.Property(x => x.Stage).HasMaxLength(32);
        operation.Property(x => x.LastErrorCode).HasMaxLength(100);
        operation.Property(x => x.Version).IsConcurrencyToken();
        operation.HasOne<Wedding>().WithMany().HasForeignKey(x => x.WeddingId).OnDelete(DeleteBehavior.Restrict);
        var outbox = model.Entity<ReceptionDeletionOutboxMessage>();
        outbox.ToTable("reception_deletion_outbox"); outbox.HasKey(x => x.Id);
        outbox.Property(x => x.Kind).HasMaxLength(100); outbox.Property(x => x.PayloadJson).HasColumnType("jsonb");
        outbox.HasIndex(x => new { x.ProcessedAt, x.CreatedAt });
        outbox.HasOne<ReceptionDeletionOperation>().WithMany().HasForeignKey(x => x.OperationId).OnDelete(DeleteBehavior.Restrict);
        var consumption = model.Entity<InvitationDeliveryConsumption>();
        consumption.ToTable("invitation_delivery_consumption", t => t.HasCheckConstraint("ck_delivery_consumption_channel", "\"Channel\" IN ('EMAIL','SMS')"));
        consumption.HasKey(x => x.JobId); consumption.Property(x => x.Channel).HasMaxLength(10);
        consumption.Property(x => x.ProviderName).HasMaxLength(20); consumption.Property(x => x.ProviderMessageId).HasMaxLength(255);
        consumption.Property(x => x.RecipientCorrelation).HasMaxLength(320); consumption.Property(x => x.ProviderStatus).HasMaxLength(32);
        consumption.HasIndex(x => new { x.WeddingId, x.Channel });
        consumption.HasOne<Wedding>().WithMany().HasForeignKey(x => x.WeddingId).OnDelete(DeleteBehavior.Restrict);
        var revoked = model.Entity<RevokedInvitationToken>();
        revoked.ToTable("revoked_invitation_tokens"); revoked.HasKey(x => x.TokenDigest); revoked.Property(x => x.TokenDigest).HasMaxLength(64);
        var retired = model.Entity<RetiredGiftReference>();
        retired.ToTable("retired_gift_references"); retired.HasKey(x => x.Code); retired.Property(x => x.Code).HasMaxLength(10);
        retired.Property(x => x.GiverNameSnapshot).HasMaxLength(150);
        retired.HasOne<Wedding>().WithMany().HasForeignKey(x => x.WeddingId).OnDelete(DeleteBehavior.Restrict);
    }

    private static void Scope<T>(ModelBuilder model) where T : class
    {
        EntityTypeBuilder<T> b = model.Entity<T>();
        b.Property<Guid?>("ReceptionId").HasColumnName("reception_id").IsRequired(false);
        b.HasIndex("WeddingId", "ReceptionId");
        b.HasOne<WeddingReception>().WithMany().HasForeignKey("WeddingId", "ReceptionId")
            .HasPrincipalKey(x => new { x.WeddingId, x.Id }).OnDelete(DeleteBehavior.Restrict);
    }
}
