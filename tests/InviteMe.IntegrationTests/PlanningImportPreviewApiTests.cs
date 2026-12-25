using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Billing;
using InviteMe.Application.Common.Errors;
using InviteMe.Domain.Guests;
using InviteMe.Infrastructure.Persistence;
using InviteMe.Infrastructure.Persistence.Adapters;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.IntegrationTests;

public sealed class PlanningImportPreviewApiTests
{
    private static PlanningRow[] Five() => [
        new PlanningRow(2, "Nguyễn Văn An", "Bác", 4, "BRIDE", GuestGroupKind.RELATIVES, "0912345678", "Có trẻ nhỏ", "an@example.com").Named(),
        new PlanningRow(3, "Trần Thị Bình", "Chị", 2, "GROOM", GuestGroupKind.FRIENDS, "0902222222").Named(),
        new(4, "Lê Văn Cường", "Anh", 1, "GROOM", GuestGroupKind.COLLEAGUES),
        new PlanningRow(5, "Phạm Thị Dung", "Cô", 3, "BRIDE", GuestGroupKind.NEIGHBORS).Named(),
        new(6, "Hoàng Minh Đức", "Anh", 1, "MUTUAL", GuestGroupKind.OTHER)];
    private static PlanningImport Commit(PlanningImport input, PlanningImportPreview preview, params int[] skip) =>
        input with { PreviewToken = preview.PreviewToken, Decisions = input.Rows!.Select(x => new PlanningImportDecision(x!.RowNumber, skip.Contains(x.RowNumber) ? "SKIP" : "CREATE_SEPARATE")).ToArray() };

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task ExistingCompanionNameAloneWarnsAndAllowsNewGuest() => CoHostPermissionTests.WithApi(async (db, factory) =>
    {
        using var owner = await CoHostPermissionTests.SignIn(factory, "import-companion-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "import-companion");
        var party = new Party { Id = Guid.NewGuid(), WeddingId = wedding.Id, RecipientName = "Trần Minh Đức" };
        var companion = new Guest { Id = Guid.NewGuid(), WeddingId = wedding.Id, PartyId = party.Id, FullName = "Lê Quang Huy" };
        db.AddRange(party, companion);
        await db.SaveChangesAsync();

        var path = $"/api/weddings/{wedding.Id}/guest-planning/imports";
        var input = new PlanningImport([new(49, "Lê Quang Huy", ExpectedPeople: 1, Email: "khach048@example.com")]);
        var response = await owner.PostAsJsonAsync(path + "/check", input);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var preview = (await response.Content.ReadFromJsonAsync<PlanningImportPreview>())!;
        var row = Assert.Single(preview.Rows);
        Assert.Equal("WARNING", row.Status);
        Assert.Contains("MATCHES_EXISTING_MEMBER", row.Reasons);
        Assert.DoesNotContain("SHARED_EMAIL", row.Reasons);
        Assert.Empty(row.Matches);

        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(Commit(input, preview)) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var commit = await owner.SendAsync(request);
        Assert.Equal(HttpStatusCode.Created, commit.StatusCode);
        var result = (await commit.Content.ReadFromJsonAsync<PlanningImportResult>())!;
        Assert.Equal(1, result.CreatedGuestCount);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task CheckFiveRowsCommitSkipReplayStaleAndPermissions() => CoHostPermissionTests.WithApi(async (db, factory) =>
    {
        using var owner = await CoHostPermissionTests.SignIn(factory, "import-preview-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "import-preview");
        var path = $"/api/weddings/{wedding.Id}/guest-planning/imports";
        async Task<PlanningImportPreview> Check(PlanningImport input)
        {
            var response = await owner.PostAsJsonAsync(path + "/check", input);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<PlanningImportPreview>())!;
        }
        async Task<HttpResponseMessage> Send(PlanningImport input, Guid key)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(input) };
            request.Headers.Add("Idempotency-Key", key.ToString()); return await owner.SendAsync(request);
        }
        var input = new PlanningImport(Five());
        var preview = await Check(input);
        Assert.Equal(5, preview.Rows.Count); Assert.Empty(preview.Errors);
        Assert.Equal(11, preview.ProposedPlaces); Assert.Empty(await db.Set<ReceptionInvitation>().ToListAsync());
        var missingCheck = await Send(input, Guid.NewGuid());
        Assert.True(missingCheck.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity);
        var key = Guid.NewGuid(); var body = Commit(input, preview);
        var response = await Send(body, key); Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var first = (await response.Content.ReadFromJsonAsync<PlanningImportResult>())!;
        Assert.Equal((5, 11), (first.CreatedGuestCount, first.CreatedPlaceCount));
        Assert.Equal(5, await db.Set<ReceptionInvitation>().CountAsync()); Assert.Equal(11, await db.Set<Guest>().CountAsync());
        var replay = await Send(body, key); Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(first.Items.Select(x => x.GuestId), (await replay.Content.ReadFromJsonAsync<PlanningImportResult>())!.Items.Select(x => x.GuestId));
        Assert.Equal(HttpStatusCode.Conflict, (await Send(body with { Decisions = body.Decisions!.Select(x => x with { Action = "SKIP" }).ToArray() }, key)).StatusCode);
        var again = await Check(input);
        Assert.Equal(["NEED_DECISION", "NEED_DECISION", "WARNING", "WARNING", "WARNING"], again.Rows.Select(row => row.Status));
        var skipped = await Send(Commit(input, again, 2, 3, 4, 5, 6), Guid.NewGuid());
        Assert.True(skipped.IsSuccessStatusCode);
        var skipResult = (await skipped.Content.ReadFromJsonAsync<PlanningImportResult>())!;
        Assert.Equal((0, 5, 0), (skipResult.CreatedGuestCount, skipResult.SkippedCount, skipResult.CreatedPlaceCount));
        Assert.Equal(5, await db.Set<ReceptionInvitation>().CountAsync());
        var changed = new PlanningImport([Five()[0] with { ExpectedPeople = 5, Note = "Ngồi gần cửa" }, new PlanningRow(9, "Khách mới", ExpectedPeople: 2).Named()]);
        var changedPreview = await Check(changed);
        Assert.Equal("NEED_DECISION", changedPreview.Rows[0].Status);
        Assert.Contains("SHARED_PHONE", changedPreview.Rows[0].Reasons);
        Assert.Contains("MATCHES_EXISTING_MEMBER", changedPreview.Rows[0].Reasons);
        var missingDecisions = await Send(Commit(changed, changedPreview) with { Decisions = [] }, Guid.NewGuid());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, missingDecisions.StatusCode);
        var changedResponse = await Send(Commit(changed, changedPreview, 2), Guid.NewGuid()); Assert.Equal(HttpStatusCode.Created, changedResponse.StatusCode);
        Assert.Equal(2, (await changedResponse.Content.ReadFromJsonAsync<PlanningImportResult>())!.CreatedPlaceCount);
        Assert.Equal(4, (await db.Set<ReceptionInvitation>().SingleAsync(x => x.Id == first.Items[0].GuestId)).ExpectedPeople);
        // Preview becomes stale when another writer changes active guest data.
        var stale = await Check(input);
        var changedInvitation = first.Items[0].GuestId;
        await db.Set<Party>().Where(p => db.Set<ReceptionInvitation>().Any(g => g.Id == changedInvitation && g.PartyId == p.Id))
            .ExecuteUpdateAsync(x => x.SetProperty(g => g.Note, "Đã đổi"));
        var staleResponse = await Send(Commit(input, stale), Guid.NewGuid()); Assert.Equal(HttpStatusCode.Conflict, staleResponse.StatusCode);
        Assert.Contains("PREVIEW_STALE", await staleResponse.Content.ReadAsStringAsync());
        var invalid = await Check(new([new(17, "An", ExpectedPeople: 13)])); Assert.Null(invalid.PreviewToken); Assert.Contains(invalid.Errors, x => x.RowNumber == 17);
        var tampered = Commit(input, await Check(input)) with { PreviewToken = "tampered" };
        Assert.Equal(HttpStatusCode.Conflict, (await Send(tampered, Guid.NewGuid())).StatusCode);
        using var outsider = await CoHostPermissionTests.SignIn(factory, "import-preview-outsider");
        Assert.Equal(HttpStatusCode.Forbidden, (await outsider.PostAsJsonAsync(path + "/check", input)).StatusCode);
        using var scoped = await CoHostPermissionTests.SignIn(factory, "import-preview-scoped");
        await CoHostPermissionTests.AddCoHostAsync(owner, scoped, wedding.Id, "GUEST_VIEW");
        Assert.Equal(HttpStatusCode.Forbidden, (await scoped.PostAsJsonAsync(path + "/check", input)).StatusCode);
        var account = (await scoped.GetFromJsonAsync<InviteMe.Application.Features.Identity.Accounts.AccountDto>("/api/auth/me"))!;
        var grants = new InviteMe.Application.Features.Weddings.CoHosts.UpdateCoHostScopesInput([
            new("GUEST_EDIT", [GuestGroupKind.RELATIVES]), new("GUEST_VIEW", [GuestGroupKind.RELATIVES])]);
        Assert.True((await owner.PutAsJsonAsync($"/api/weddings/{wedding.Id}/co-hosts/{account.Id}/scopes", grants)).IsSuccessStatusCode);
        var scopeDenied = await scoped.PostAsJsonAsync(path + "/check", input);
        Assert.Equal(HttpStatusCode.Forbidden, scopeDenied.StatusCode);
        Assert.Contains("GUEST_IMPORT_REQUIRES_WEDDING_SCOPE", await scopeDenied.Content.ReadAsStringAsync());
        using var anonymous = factory.CreateHttpsClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync(path + "/check", input)).StatusCode);
        Assert.Equal(6, await db.Set<ReceptionInvitation>().CountAsync());
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task QuotaOnlyCountsSelectedAndConcurrentCommitIsStale() => CoHostPermissionTests.WithApi(async (db, factory) =>
    {
        using var owner = await CoHostPermissionTests.SignIn(factory, "import-quota-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "import-quota");
        var protection = new EphemeralDataProtectionProvider();
        var store = new GuestPlanningStore(db, new TestQuota(db, 3), protection);
        var input = new PlanningImport([new PlanningRow(2, "Skip 4 suất", ExpectedPeople: 4).Named(), new PlanningRow(3, "Tạo 2 suất", ExpectedPeople: 2).Named()]);
        var preview = await store.CheckImportAsync(wedding.Id, input, default);
        Assert.Equal(3, preview.QuotaRemaining);
        var quotaError = await Assert.ThrowsAsync<ApplicationProblemException>(() => store.ImportAsync(wedding.Id, Guid.NewGuid(), Commit(input, preview), wedding.OwnerUserId, default));
        Assert.Equal("PLAN_LIMIT_REACHED", quotaError.Code);
        Assert.Equal(0, await db.Set<ReceptionInvitation>().CountAsync());
        var result = await store.ImportAsync(wedding.Id, Guid.NewGuid(), Commit(input, preview, 2), wedding.OwnerUserId, default);
        Assert.Equal(2, result.Result!.CreatedPlaceCount);
        var next = new PlanningImport([new(8, "Cùng một khách", ExpectedPeople: 1)]);
        var before = await store.CheckImportAsync(wedding.Id, next, default);
        var commit = Commit(next, before);
        var options = new DbContextOptionsBuilder<InviteMeDbContext>().UseNpgsql(db.Database.GetConnectionString(), n => n.MigrationsHistoryTable("__EFMigrationsHistory", "inviteme")).Options;
        async Task<bool> Attempt()
        {
            await using var connection = new InviteMeDbContext(options);
            var worker = new GuestPlanningStore(connection, new TestQuota(connection, 3), protection);
            try { await worker.ImportAsync(wedding.Id, Guid.NewGuid(), commit, wedding.OwnerUserId, default); return true; }
            catch (ApplicationProblemException error) { Assert.Equal("PREVIEW_STALE", error.Code); return false; }
        }
        var outcomes = await Task.WhenAll(Attempt(), Attempt()); Assert.Single(outcomes, x => x);
        Assert.Equal(3, await db.Set<ReceptionInvitation>().SumAsync(x => x.Members.Count(s => s.ArchivedAt == null)));
        var larger = new GuestPlanningStore(db, new TestQuota(db, 10), protection);
        var retryInput = new PlanningImport([new(20, "Retry đồng thời", ExpectedPeople: 1)]);
        var retryBody = Commit(retryInput, await larger.CheckImportAsync(wedding.Id, retryInput, default));
        var sameKey = Guid.NewGuid();
        async Task<PlanningImportOutcome> Retry()
        {
            await using var connection = new InviteMeDbContext(options);
            return await new GuestPlanningStore(connection, new TestQuota(connection, 10), protection)
                .ImportAsync(wedding.Id, sameKey, retryBody, wedding.OwnerUserId, default);
        }
        var retries = await Task.WhenAll(Retry(), Retry());
        Assert.Single(retries, x => x.Replayed);
        Assert.Equal(retries[0].Result!.Items[0].GuestId, retries[1].Result!.Items[0].GuestId);
        // Expired or cross-wedding tokens cannot authorize another import.
        var protector = protection.CreateProtector("InviteMe.GuestImportPreview.v1");
        var stamp = System.Text.Json.Nodes.JsonNode.Parse(protector.Unprotect(retryBody.PreviewToken!))!;
        stamp["ExpiresAt"] = DateTimeOffset.UtcNow.AddMinutes(-1).ToString("O");
        var expired = retryBody with { PreviewToken = protector.Protect(stamp.ToJsonString()) };
        var expiredError = await Assert.ThrowsAsync<ApplicationProblemException>(() => larger.ImportAsync(wedding.Id, Guid.NewGuid(), expired, wedding.OwnerUserId, default));
        Assert.Equal("PREVIEW_STALE", expiredError.Code);
        var elsewhere = await CoHostPermissionTests.CreateWedding(db, owner, "import-quota-elsewhere");
        var fresh = Commit(retryInput, await larger.CheckImportAsync(wedding.Id, retryInput, default));
        var foreignError = await Assert.ThrowsAsync<ApplicationProblemException>(() => larger.ImportAsync(elsewhere.Id, Guid.NewGuid(), fresh, elsewhere.OwnerUserId, default));
        Assert.Equal("PREVIEW_STALE", foreignError.Code);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task MidTransactionFailureRollsBackAndArchivedOrInvalidOldContactsDoNotBlock() => CoHostPermissionTests.WithApi(async (db, factory) =>
    {
        using var owner = await CoHostPermissionTests.SignIn(factory, "import-rollback-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "import-rollback");
        var old = new ReceptionInvitation { Id = Guid.NewGuid(), WeddingId = wedding.Id, RecipientName = "Archived", AdditionalGuestAllowance = 1, ArchivedAt = DateTimeOffset.UtcNow };
        var bad = new ReceptionInvitation { Id = Guid.NewGuid(), WeddingId = wedding.Id, RecipientName = "Old", AdditionalGuestAllowance = 1 };
        // Archive the group as well: archiving one reception invitation no longer retires shared identity.
        old.Party!.ArchivedAt = old.ArchivedAt;
        db.AddRange(old, bad);
        db.Add(new Guest { Id = Guid.NewGuid(), WeddingId = wedding.Id, PartyId = bad.PartyId, ReceptionInvitationId = bad.Id, InvitationOrder = 1, FullName = "Old", Phone = "invalid old" });
        await db.SaveChangesAsync();
        var existingSlots = await db.Set<Guest>().IgnoreQueryFilters().Select(s => s.Id).OrderBy(id => id).ToArrayAsync();
        var store = new GuestPlanningStore(db, new TestQuota(db, 100), new EphemeralDataProtectionProvider());
        var input = new PlanningImport([new(2, "Archived", ExpectedPeople: 1), new PlanningRow(3, "New", ExpectedPeople: 2, Phone: "0912345678").Named()]);
        var preview = await store.CheckImportAsync(wedding.Id, input, default);
        Assert.All(preview.Rows, x => Assert.Empty(x.Matches));
        await db.Database.ExecuteSqlRawAsync("CREATE FUNCTION inviteme.test_fail_import() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN IF NEW.\"Position\"=2 THEN RAISE EXCEPTION 'test import rollback'; END IF; RETURN NEW; END $$; CREATE TRIGGER test_fail_import BEFORE INSERT ON inviteme.guests FOR EACH ROW EXECUTE FUNCTION inviteme.test_fail_import();");
        var key = Guid.NewGuid(); var body = Commit(input, preview);
        await Assert.ThrowsAsync<DbUpdateException>(() => store.ImportAsync(wedding.Id, key, body, wedding.OwnerUserId, default));
        db.ChangeTracker.Clear();
        Assert.Equal(2, await db.Set<ReceptionInvitation>().CountAsync()); Assert.Equal(0, await db.Set<IdempotencyReceipt>().CountAsync());
        Assert.Equal(existingSlots, await db.Set<Guest>().IgnoreQueryFilters().Select(s => s.Id).OrderBy(id => id).ToArrayAsync());
        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER test_fail_import ON inviteme.guests; DROP FUNCTION inviteme.test_fail_import();");
        var successful = await store.ImportAsync(wedding.Id, key, body, wedding.OwnerUserId, default);
        Assert.Equal(2, successful.Result!.CreatedGuestCount);
        Assert.Equal("invalid old", (await db.Set<ReceptionInvitation>().SingleAsync(x => x.Id == bad.Id)).Phone);
    });

    private sealed class TestQuota(InviteMeDbContext db, int maximum) : IWeddingEntitlements
    {
        private Task<int> Used(Guid id, CancellationToken ct) => db.Set<ReceptionInvitation>().Where(x => x.WeddingId == id && x.ArchivedAt == null).SumAsync(x => x.Members.Count(s => s.ArchivedAt == null), ct);
        public async Task<WeddingPlanDto> GetAsync(Guid id, CancellationToken ct) => new(id, "TEST", "Test", false, new PlanLimits(GuestPlaces: maximum), new(await Used(id, ct)), null);
        public async Task RequireQuotaAsync(Guid id, PlanQuota quota, int adding, CancellationToken ct)
        { if (await Used(id, ct) + adding > maximum) throw new ApplicationProblemException(ProblemKind.Forbidden, "PLAN_LIMIT_REACHED", "Vượt quota"); }
        public Task<IReadOnlyList<PlanDto>> PlansAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task RequireFeatureAsync(Guid id, PlanFeature feature, CancellationToken ct) => throw new NotSupportedException();
        public Task<PlanLimits> LimitsAsync(Guid id, CancellationToken ct) => Task.FromResult(new PlanLimits(GuestPlaces: maximum));
        public Task<bool> BrandingBadgeForSlugAsync(string slug, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> BrandingBadgeForGuestAsync(string token, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool?> PublicLinkOpenAsync(string slug, CancellationToken ct) => throw new NotSupportedException();
    }
}
