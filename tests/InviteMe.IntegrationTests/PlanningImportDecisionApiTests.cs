using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Billing;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Seating;
using InviteMe.Domain.Rsvps;
using InviteMe.Infrastructure.Persistence;
using InviteMe.Infrastructure.Persistence.Adapters;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.IntegrationTests;
public sealed class PlanningImportDecisionApiTests
{
    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task RetiredActionsRejectEntireBatchAndPreserveMembersSeatAndLock() => ReceptionFixture.WithApi(async (setup, factory) =>
    {
        using var owner = await CoHostPermissionTests.SignIn(factory, "merge-import-slot-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(setup, owner, "merge-import-slot");
        await using var db = await ReceptionFixture.ForWedding(setup, wedding.Id, openRsvp: false);
        var store = Store(db);
        var invitation = await Seed(db, store, wedding.Id, wedding.OwnerUserId, named: true);
        var slots = await db.Set<Guest>().Where(s => s.ReceptionInvitationId == invitation.Id).OrderBy(s => s.InvitationOrder).ToListAsync();
        var protectedSlot = slots.Last();
        Assert.Equal(invitation.Id, protectedSlot.ReceptionInvitationId);
        var table = new SeatingTable { Id = Guid.NewGuid(), WeddingId = wedding.Id, Name = "Protected seat", Capacity = 4 };
        db.Add(table);
        db.Add(new SeatAssignment { GuestId = protectedSlot.Id, TableId = table.Id, SeatNumber = 1 });
        db.Add(InvitationRsvpLock.Create(wedding.Id, invitation.Id, wedding.OwnerUserId, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
        foreach (var action in new[] { "UPDATE", "ALLOCATE_EXISTING" })
        {
            var input = new PlanningImport([new(2, invitation.RecipientName), new(3, "New party")],
                Decisions: [new(2, action), new(3, "CREATE_SEPARATE")]);
            var preview = await store.CheckImportAsync(wedding.Id, input, default);
            Assert.Contains(preview.Errors, x => x.RowNumber == 2 && x.Code == "IMPORT_ACTION_NOT_SUPPORTED");
            var outcome = await store.ImportAsync(wedding.Id, Guid.NewGuid(),
                input with { PreviewToken = preview.PreviewToken }, wedding.OwnerUserId, default);
            Assert.Null(outcome.Result);
            Assert.Contains(outcome.Errors, x => x.RowNumber == 2 && x.Code == "IMPORT_ACTION_NOT_SUPPORTED");
        }
        db.ChangeTracker.Clear();
        var unchanged = await db.Set<ReceptionInvitation>().SingleAsync();
        Assert.Equal(invitation.Version, unchanged.Version);
        Assert.True(await db.Set<InvitationRsvpLock>().AnyAsync(x => x.ReceptionInvitationId == invitation.Id));
        Assert.Empty(await db.Set<GuestImportTask>().ToListAsync());
        Assert.Equal(4, await db.Set<Guest>().CountAsync(s => s.ReceptionInvitationId == invitation.Id));
        Assert.True(await db.Set<Guest>().AnyAsync(s => s.Id == protectedSlot.Id));
        Assert.True(await db.Set<SeatAssignment>().AnyAsync(s => s.GuestId == protectedSlot.Id));
    });
    private static GuestPlanningStore Store(InviteMeDbContext db, int max = 50) => new(db, new Quota(db, max), new EphemeralDataProtectionProvider());
    private static async Task<ReceptionInvitation> Seed(InviteMeDbContext db, GuestPlanningStore store, Guid wedding, Guid actor, bool named = false)
    {
        // Without names the invitation has one person and an allowance of three more.
        var result = await store.CreateAsync(wedding, Guid.NewGuid(), new CreatePlanningGuest("Nguyễn Văn An", "Bác", "BRIDE", GuestGroupKind.RELATIVES, "0901111111", "Có trẻ nhỏ", AdditionalGuestAllowance: 3) is var guest && named ? guest.Named(4) with { AdditionalGuestAllowance = 0 } : guest, actor, default);
        return await db.Set<ReceptionInvitation>().SingleAsync(x => x.Id == result.Guest.Id);
    }
    private static async Task<PlanningImport> Checked(GuestPlanningStore store, Guid wedding, PlanningRow[] rows, params PlanningImportDecision[] decisions)
    {
        var input = new PlanningImport(rows, Decisions: decisions);
        var preview = await store.CheckImportAsync(wedding, input, default);
        return input with { PreviewToken = preview.PreviewToken };
    }

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task MatchingNameAndContactRequireConfirmationBeforeCreatingASeparateParty() => ReceptionFixture.WithApi(async (setup, factory) => {
        using var owner = await CoHostPermissionTests.SignIn(factory, "contact-unique");
        var wedding = await CoHostPermissionTests.CreateWedding(setup, owner, "contact-unique");
        await using var db = await ReceptionFixture.ForWedding(setup, wedding.Id, openRsvp: false);
        var store = Store(db);
        var guest = await Seed(db, store, wedding.Id, wedding.OwnerUserId);
        var duplicate = new CreatePlanningGuest("Nguyễn Văn An", Phone: "+84901111111");
        var error = await Assert.ThrowsAsync<ApplicationProblemException>(() =>
            store.CreateAsync(wedding.Id, Guid.NewGuid(), duplicate, wedding.OwnerUserId, default));
        Assert.Equal("LOCAL_DUPLICATE_CONFIRMATION_REQUIRED", error.Code);

        var row = new PlanningRow(2, "Nguyễn Văn An", Phone: "+84901111111");
        var preview = await store.CheckImportAsync(wedding.Id, new([row]), default);
        Assert.Equal("NEED_DECISION", Assert.Single(preview.Rows).Status);
        Assert.Equal(guest.Id, (await db.Set<ReceptionInvitation>().SingleAsync()).Id);
        var body = await Checked(store, wedding.Id, [row], new PlanningImportDecision(2, "CREATE_SEPARATE"));
        var result = await store.ImportAsync(wedding.Id, Guid.NewGuid(), body, wedding.OwnerUserId, default);
        Assert.Empty(result.Errors);
        Assert.NotEqual(guest.Id, Assert.Single(result.Result!.Items).GuestId);
        Assert.Equal(2, await db.Set<ReceptionInvitation>().CountAsync());

        await store.CreateAsync(wedding.Id, Guid.NewGuid(),
            new("Nguyễn Văn An", Email: "binh@example.com"), wedding.OwnerUserId, default);
        var edit = new UpdatePlanningGuest(guest.Version, guest.RecipientName, guest.Honorific, guest.Side,
            GuestGroupKind.RELATIVES, guest.Phone, guest.Note, "BINH@example.com");
        var editError = await Assert.ThrowsAsync<ApplicationProblemException>(() =>
            store.UpdateAsync(wedding.Id, guest.Id, edit, wedding.OwnerUserId, default));
        Assert.Equal("LOCAL_DUPLICATE_CONFIRMATION_REQUIRED", editError.Code);
    });

    private sealed class Quota(InviteMeDbContext db, int max) : IWeddingEntitlements
    {
        private Task<int> Used(Guid id, CancellationToken ct) => db.Set<ReceptionInvitation>().Where(x => x.WeddingId == id && x.ArchivedAt == null).SumAsync(x => x.Members.Count(s => s.ArchivedAt == null), ct);
        public async Task<WeddingPlanDto> GetAsync(Guid id, CancellationToken ct) => new(id, "TEST", "Test", false, new PlanLimits(GuestPlaces: max), new(await Used(id, ct)), null);
        public async Task RequireQuotaAsync(Guid id, PlanQuota quota, int adding, CancellationToken ct) { if (await Used(id, ct) + adding > max) throw new ApplicationProblemException(ProblemKind.Forbidden, "PLAN_LIMIT_REACHED", "Quota"); }
        public Task<IReadOnlyList<PlanDto>> PlansAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task RequireFeatureAsync(Guid id, PlanFeature feature, CancellationToken ct) => throw new NotSupportedException();
        public Task<PlanLimits> LimitsAsync(Guid id, CancellationToken ct) => Task.FromResult(new PlanLimits(GuestPlaces: max));
        public Task<bool> BrandingBadgeForSlugAsync(string slug, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> BrandingBadgeForGuestAsync(string token, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool?> PublicLinkOpenAsync(string slug, CancellationToken ct) => throw new NotSupportedException();
    }
}
