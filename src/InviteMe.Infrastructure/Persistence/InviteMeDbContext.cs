using InviteMe.Domain.AI;
using InviteMe.Domain.Audit;
using InviteMe.Domain.Billing;
using InviteMe.Domain.Gifts;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Invitations;
using InviteMe.Domain.Notifications;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.Identity;
using InviteMe.Domain.Weddings;
using InviteMe.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;

namespace InviteMe.Infrastructure.Persistence;

public sealed class InviteMeDbContext(DbContextOptions<InviteMeDbContext> options,
    InviteMe.Application.Features.Weddings.Receptions.ReceptionExecutionContext? receptionContext = null)
    : IdentityDbContext<ApplicationUser, ApplicationRole, Guid>(options)
{
    public Guid? CurrentReceptionId => receptionContext?.ReceptionId;
    public InviteMe.Application.Features.Weddings.Receptions.ReceptionExecutionContext? ReceptionContext => receptionContext;
    public DbSet<Wedding> Weddings => Set<Wedding>();
    public DbSet<WeddingMember> WeddingMembers => Set<WeddingMember>();
    public DbSet<WeddingMemberPermission> WeddingMemberPermissions => Set<WeddingMemberPermission>();
    public DbSet<WeddingMemberGroupPermission> WeddingMemberGroupPermissions => Set<WeddingMemberGroupPermission>();
    public DbSet<CoHostInvitation> CoHostInvitations => Set<CoHostInvitation>();
    public DbSet<CoHostInvitationGrant> CoHostInvitationGrants => Set<CoHostInvitationGrant>();
    public DbSet<Permission> Permissions => Set<Permission>();
    public DbSet<RolePermission> RolePermissions => Set<RolePermission>();
    public DbSet<Plan> Plans => Set<Plan>();
    public DbSet<Subscription> Subscriptions => Set<Subscription>();
    public DbSet<InvitationTemplate> Templates => Set<InvitationTemplate>();
    public DbSet<StoryTemplate> StoryTemplates => Set<StoryTemplate>();
    public DbSet<WeddingSettings> WeddingSettings => Set<WeddingSettings>();
    public DbSet<WeddingAnnouncement> WeddingAnnouncements => Set<WeddingAnnouncement>();
    public DbSet<AnnouncementTemplate> AnnouncementTemplates => Set<AnnouncementTemplate>();
    public DbSet<WeddingWebsiteVersion> WeddingWebsiteVersions => Set<WeddingWebsiteVersion>();
    public DbSet<WeddingEvent> WeddingEvents => Set<WeddingEvent>();
    public DbSet<InviteMe.Infrastructure.Persistence.Adapters.StoryWishRow> StoryWishes => Set<InviteMe.Infrastructure.Persistence.Adapters.StoryWishRow>();
    public DbSet<InviteMe.Infrastructure.Persistence.Adapters.StoryWishInteractionRow> StoryWishInteractions => Set<InviteMe.Infrastructure.Persistence.Adapters.StoryWishInteractionRow>();
    public DbSet<InvitationDraft> InvitationDrafts => Set<InvitationDraft>();
    public DbSet<InvitationSendBatch> InvitationSendBatches => Set<InvitationSendBatch>();
    public DbSet<InvitationSendJob> InvitationSendJobs => Set<InvitationSendJob>();
    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<InviteMe.Infrastructure.Notifications.AccountConfirmationEmailJob> AccountConfirmationEmailJobs => Set<InviteMe.Infrastructure.Notifications.AccountConfirmationEmailJob>();
    public DbSet<ThankYouMessage> ThankYouMessages => Set<ThankYouMessage>();
    public DbSet<ThankYouSendBatch> ThankYouSendBatches => Set<ThankYouSendBatch>();
    public DbSet<ThankYouSendJob> ThankYouSendJobs => Set<ThankYouSendJob>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        base.ConfigureConventions(configurationBuilder);
        // The SQL schema owns indexes; do not invent indexes for every mapped FK.
        configurationBuilder.Conventions.Remove(typeof(ForeignKeyIndexConvention));
    }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.HasDefaultSchema("inviteme");
        builder.ApplyConfigurationsFromAssembly(typeof(InviteMeDbContext).Assembly);
        Configurations.ReceptionExpansion.Configure(builder);
        FilterReception<InviteMe.Domain.CheckIn.ReceptionArrivalRecord>(builder);
        FilterReception<ReceptionInvitation>(builder); FilterReception<IdempotencyReceipt>(builder);
        FilterReception<GuestImportTask>(builder); FilterReception<InviteMe.Domain.Seating.SeatingTable>(builder);
        FilterReception<InviteMe.Domain.Seating.SeatingPlan>(builder); FilterReception<InviteMe.Domain.Seating.SeatingPlanBaseline>(builder); FilterReception<RsvpResponse>(builder);
        FilterReception<WeddingRsvpSettings>(builder); FilterReception<RsvpChangeRequest>(builder);
        FilterReception<InvitationRsvpLock>(builder); FilterReception<RsvpReminder>(builder);
        FilterReception<InviteMe.Domain.CheckIn.GuestCheckIn>(builder); FilterReception<InvitationDraft>(builder);
        FilterReception<InvitationSendBatch>(builder); FilterReception<InvitationSendJob>(builder);
        FilterReception<InvitationWordingSettings>(builder);
    }

    private void FilterReception<T>(ModelBuilder builder) where T : class => builder.Entity<T>()
        .HasQueryFilter(row => EF.Property<Guid?>(row, "ReceptionId") == CurrentReceptionId);

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        ApplyReceptionOwnership();
        NormalizeInvitationOwnership();
        var retired = CandidateTokenDigests();
        if (retired.Length > 0 && Set<RevokedInvitationToken>().Any(t => retired.Contains(t.TokenDigest))) throw RetiredTokenError();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }
    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        ApplyReceptionOwnership();
        NormalizeInvitationOwnership();
        var retired = CandidateTokenDigests();
        if (retired.Length > 0 && await Set<RevokedInvitationToken>().AnyAsync(t => retired.Contains(t.TokenDigest), cancellationToken)) throw RetiredTokenError();
        return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    private void NormalizeInvitationOwnership()
    {
        foreach (var entry in ChangeTracker.Entries<Guest>().Where(e => e.State == EntityState.Added ||
                     e.State == EntityState.Modified && e.Property(x => x.ReceptionInvitationId).IsModified).ToArray())
        {
            var person = entry.Entity;
            var invitation = Set<ReceptionInvitation>().Local.FirstOrDefault(i => i.Id == person.ReceptionInvitationId)
                ?? Set<ReceptionInvitation>().IgnoreQueryFilters().IgnoreAutoIncludes().Single(i => i.Id == person.ReceptionInvitationId);
            if (person.WeddingId != invitation.WeddingId)
                throw new InvalidOperationException("Invitation member must belong to the same wedding.");
        }
    }

    private string[] CandidateTokenDigests() => ChangeTracker.Entries<ReceptionInvitation>()
        .Where(e => e.Entity.InvitationToken != null && (e.State == EntityState.Added || e.Property(x => x.InvitationToken).IsModified))
        .Select(e => RevokedInvitationToken.Digest(e.Entity.InvitationToken!))
        .Distinct().ToArray();
    private static InviteMe.Application.Common.Errors.ApplicationProblemException RetiredTokenError() => new(
        InviteMe.Application.Common.Errors.ProblemKind.Conflict, "INVITATION_TOKEN_RETIRED", "A permanently retired invitation token cannot be reused.");
    private void ApplyReceptionOwnership()
    {
        // Raw isolated migration tests deliberately construct an options-only context to test DB constraints.
        if (receptionContext is null) return;
        foreach (var entry in ChangeTracker.Entries().Where(x => x.State is EntityState.Added or EntityState.Modified or EntityState.Deleted))
        {
            var property = entry.Metadata.FindProperty("ReceptionId");
            if (property is null || (!property.IsShadowProperty() && entry.Entity is not InviteMe.Domain.CheckIn.ReceptionArrivalRecord)) continue;

            // Linking the same person across reception-specific guest profiles is a wedding-wide,
            // owner-only operation. Permit only its identity marker and concurrency version to
            // change across reception scope; all other guest edits remain scoped below.
            var modifiedProperties = entry.Properties.Where(x => x.IsModified).Select(x => x.Metadata.Name).ToArray();
            if (entry.Entity is ReceptionInvitation && entry.State == EntityState.Modified &&
                (!receptionContext.WeddingId.HasValue || Equals(entry.Property("WeddingId").CurrentValue, receptionContext.WeddingId.Value)) &&
                modifiedProperties.Contains(nameof(ReceptionInvitation.ThankYouIdentityId)) &&
                modifiedProperties.All(x => x is nameof(ReceptionInvitation.ThankYouIdentityId) or nameof(ReceptionInvitation.Version))) continue;

            var ownership = entry.Property("ReceptionId");
            if (entry.Entity is ReceptionInvitation or GuestImportTask && !CurrentReceptionId.HasValue &&
                (!receptionContext.WeddingId.HasValue || Equals(entry.Property("WeddingId").CurrentValue, receptionContext.WeddingId.Value)))
                continue;
            if (entry.State == EntityState.Added && CurrentReceptionId.HasValue)
                ownership.CurrentValue = CurrentReceptionId;
            if (!Equals(ownership.CurrentValue, CurrentReceptionId) ||
                (CurrentReceptionId.HasValue && !Equals(entry.Property("WeddingId").CurrentValue, receptionContext.WeddingId)))
                throw new InviteMe.Application.Common.Errors.ApplicationProblemException(
                    InviteMe.Application.Common.Errors.ProblemKind.NotFound, "RECEPTION_RECORD_NOT_FOUND", "Record is unavailable in this reception.");
        }
    }

    // Worker/provider receipt boundary: cross-Reception delivery updates only, never guest or scope writes.
    internal async Task<int> SaveInvitationDeliveryAsync(CancellationToken ct)
    {
        var deliveryFields = new HashSet<string>(StringComparer.Ordinal) {
            "Status", "ProviderName", "ProviderMessageId", "ProviderAcceptedAt", "ProviderStatusUpdatedAt", "DeliveredAt",
            "SentAt", "LastErrorCode", "LeaseId", "LeaseUntil", "AttemptCount", "NextAttemptAt" };
        var changed = ChangeTracker.Entries().Where(x => x.State is EntityState.Added or EntityState.Modified or EntityState.Deleted).ToArray();
        foreach (var entry in changed)
        {
            if (entry.Entity is InviteMe.Domain.Audit.AuditLog && entry.State == EntityState.Added) continue;
            if (entry.Entity is not InvitationSendJob job || entry.State != EntityState.Modified ||
                entry.Properties.Any(p => p.IsModified && !deliveryFields.Contains(p.Metadata.Name)))
                throw new InvalidOperationException("Only delivery state updates may cross reception scopes.");
            var receptionId = entry.Property("ReceptionId").CurrentValue as Guid?;
            if (receptionId is { } rid && job.Status == "SENDING" && job.LeaseId is { } leaseId)
                await Adapters.ReceptionDispatchPersistence.Start(this, job.WeddingId, rid, job.Id, "INVITATION", leaseId, DateTimeOffset.UtcNow, ct, job.Recipient, job.ProviderName);
            var evidence = await Set<InvitationDeliveryConsumption>().FindAsync([job.Id], ct);
            if (evidence is null)
            {
                evidence = new() { JobId = job.Id, WeddingId = job.WeddingId, ReceptionId = receptionId ?? Guid.Empty,
                    Channel = job.Channel, CreatedAt = job.CreatedAt,
                    RecipientCorrelation = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(job.Recipient))) };
                Add(evidence);
            }
            evidence.ProviderName = job.ProviderName; evidence.ProviderMessageId = job.ProviderMessageId;
            evidence.ProviderStatus = job.Status; evidence.ProviderStatusUpdatedAt = job.ProviderStatusUpdatedAt;
            if (receptionId.HasValue)
                await Adapters.ReceptionDispatchPersistence.Result(this, job.Id, "INVITATION", null, job.Status, job.ProviderName, job.ProviderMessageId,
                    job.ProviderStatusUpdatedAt, job.LastErrorCode, ct);
        }
        return await base.SaveChangesAsync(true, ct);
    }

    public Task<bool> ReceptionHasStartedAsync(Guid weddingId, CancellationToken ct, Guid? receptionId = null)
    {
        var id = receptionId ?? CurrentReceptionId;
        return Set<WeddingReception>().AnyAsync(r => r.WeddingId == weddingId && r.Id == id && r.ReceptionStartedAt != null, ct);
    }

    public async Task RequirePreparationAsync(Guid weddingId, CancellationToken ct, Guid? receptionId = null)
    {
        if (await ReceptionHasStartedAsync(weddingId, ct, receptionId))
            throw new InviteMe.Application.Common.Errors.ApplicationProblemException(InviteMe.Application.Common.Errors.ProblemKind.BusinessRule,
                "RECEPTION_ALREADY_STARTED", "Tiệc đang đón khách. Thao tác chuẩn bị đã được khóa.");
    }

    public async Task RequireActiveReceptionAsync(Guid weddingId, CancellationToken ct)
    {
        if (CurrentReceptionId is not { } receptionId) return;
        if (receptionContext!.WeddingId != weddingId)
            throw new InviteMe.Application.Common.Errors.ApplicationProblemException(
                InviteMe.Application.Common.Errors.ProblemKind.NotFound, "RECEPTION_UNAVAILABLE", "Reception is unavailable.");
        var status = await Set<WeddingReception>().AsNoTracking()
            .Where(x => x.Id == receptionId && x.WeddingId == weddingId)
            .Select(x => (WeddingReceptionStatus?)x.Status)
            .SingleOrDefaultAsync(ct);
        if (status == WeddingReceptionStatus.FINALIZED)
            throw new InviteMe.Application.Common.Errors.ApplicationProblemException(
                InviteMe.Application.Common.Errors.ProblemKind.BusinessRule, "RECEPTION_FINALIZED", "Tiệc đã kết thúc; dữ liệu chỉ được xem.");
        if (status != WeddingReceptionStatus.ACTIVE)
            throw new InviteMe.Application.Common.Errors.ApplicationProblemException(
                InviteMe.Application.Common.Errors.ProblemKind.NotFound, "RECEPTION_UNAVAILABLE", "Reception is unavailable.");
    }
}
