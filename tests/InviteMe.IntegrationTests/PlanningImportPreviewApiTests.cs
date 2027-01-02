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
        new PlanningRow(2, "Nguyễn Văn An", "Bác", "BRIDE", GuestGroupKind.RELATIVES, "0912345678", "Có trẻ nhỏ", "an@example.com").Named(4),
        new PlanningRow(3, "Trần Thị Bình", "Chị", "GROOM", GuestGroupKind.FRIENDS, "0902222222").Named(2),
        new(4, "Lê Văn Cường", "Anh", "GROOM", GuestGroupKind.COLLEAGUES),
        new PlanningRow(5, "Phạm Thị Dung", "Cô", "BRIDE", GuestGroupKind.NEIGHBORS).Named(3),
        new(6, "Hoàng Minh Đức", "Anh", "MUTUAL", GuestGroupKind.OTHER)];
    private static PlanningImport Commit(PlanningImport input, PlanningImportPreview preview, params int[] skip) =>
        input with { PreviewToken = preview.PreviewToken, Decisions = input.Rows!.Select(x => new PlanningImportDecision(x!.RowNumber, skip.Contains(x.RowNumber) ? "SKIP" : "CREATE_SEPARATE")).ToArray() };

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task ExistingCompanionNameAloneWarnsAndAllowsNewGuest() => ReceptionFixture.WithApi(async (setup, factory) =>
    {
        using var owner = await CoHostPermissionTests.SignIn(factory, "import-companion-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(setup, owner, "import-companion");
        await using var db = await ReceptionFixture.ForWedding(setup, wedding.Id);
        var party = new ReceptionInvitation { Id = Guid.NewGuid(), WeddingId = wedding.Id, PartyName = "Trần Minh Đức" };
        var companion = new Guest { Id = Guid.NewGuid(), WeddingId = wedding.Id, ReceptionInvitationId = party.Id, FullName = "Lê Quang Huy" };
        db.AddRange(party, companion);
        await db.SaveChangesAsync();

        var path = $"/api/weddings/{wedding.Id}/receptions/{db.CurrentReceptionId}/guest-planning/imports";
        var input = new PlanningImport([new(49, "Lê Quang Huy", Email: "khach048@example.com")]);
        var response = await owner.PostAsJsonAsync(path + "/check", input);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var preview = (await response.Content.ReadFromJsonAsync<PlanningImportPreview>())!;
        var row = Assert.Single(preview.Rows);
        Assert.Equal("WARNING", row.Status);
        Assert.Contains("SAME_NAME_NO_CONTACT", row.Reasons);
        Assert.DoesNotContain("SHARED_EMAIL", row.Reasons);
        Assert.Equal(party.Id, Assert.Single(row.Matches).GuestId);

        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(Commit(input, preview)) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var commit = await owner.SendAsync(request);
        Assert.Equal(HttpStatusCode.Created, commit.StatusCode);
        var result = (await commit.Content.ReadFromJsonAsync<PlanningImportResult>())!;
        Assert.Equal(1, result.CreatedGroupCount);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task CheckFiveRowsCommitSkipReplayStaleAndPermissions() => ReceptionFixture.WithApi(async (setup, factory) =>
    {
        using var owner = await CoHostPermissionTests.SignIn(factory, "import-preview-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(setup, owner, "import-preview");
        await using var db = await ReceptionFixture.ForWedding(setup, wedding.Id);
        var path = $"/api/weddings/{wedding.Id}/receptions/{db.CurrentReceptionId}/guest-planning/imports";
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
        Assert.Equal(11, preview.ProposedGuestCount); Assert.Empty(await db.Set<ReceptionInvitation>().ToListAsync());
        var missingCheck = await Send(input, Guid.NewGuid());
        Assert.True(missingCheck.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity);
        var key = Guid.NewGuid(); var body = Commit(input, preview);
        var response = await Send(body, key); Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var first = (await response.Content.ReadFromJsonAsync<PlanningImportResult>())!;
        Assert.Equal((5, 11), (first.CreatedGroupCount, first.CreatedGuestCount));
        Assert.Equal(5, await db.Set<ReceptionInvitation>().CountAsync()); Assert.Equal(11, await db.Set<Guest>().CountAsync());
        var replay = await Send(body, key); Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(first.Items.Select(x => x.GuestId), (await replay.Content.ReadFromJsonAsync<PlanningImportResult>())!.Items.Select(x => x.GuestId));
        Assert.Equal(HttpStatusCode.Conflict, (await Send(body with { Decisions = body.Decisions!.Select(x => x with { Action = "SKIP" }).ToArray() }, key)).StatusCode);
        var again = await Check(input);
        Assert.Equal(["NEED_DECISION", "NEED_DECISION", "WARNING", "WARNING", "WARNING"], again.Rows.Select(row => row.Status));
        var skipped = await Send(Commit(input, again, 2, 3, 4, 5, 6), Guid.NewGuid());
        Assert.True(skipped.IsSuccessStatusCode);
        var skipResult = (await skipped.Content.ReadFromJsonAsync<PlanningImportResult>())!;
        Assert.Equal((0, 5, 0), (skipResult.CreatedGroupCount, skipResult.SkippedCount, skipResult.CreatedGuestCount));
        Assert.Equal(5, await db.Set<ReceptionInvitation>().CountAsync());
        var changed = new PlanningImport([Five()[0] with { Note = "Ngồi gần cửa" }, new PlanningRow(9, "Khách mới").Named(2)]);
        var changedPreview = await Check(changed);
        Assert.Equal("NEED_DECISION", changedPreview.Rows[0].Status);
        Assert.Contains("SHARED_PHONE", changedPreview.Rows[0].Reasons);
        Assert.Contains(changedPreview.Rows[0].Matches, candidate => candidate.GuestId == first.Items[0].GuestId);
        var missingDecisions = await Send(Commit(changed, changedPreview) with { Decisions = [] }, Guid.NewGuid());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, missingDecisions.StatusCode);
        var changedResponse = await Send(Commit(changed, changedPreview, 2), Guid.NewGuid()); Assert.Equal(HttpStatusCode.Created, changedResponse.StatusCode);
        Assert.Equal(2, (await changedResponse.Content.ReadFromJsonAsync<PlanningImportResult>())!.CreatedGuestCount);
        Assert.Equal(4, (await db.Set<ReceptionInvitation>().Include(x => x.Members).SingleAsync(x => x.Id == first.Items[0].GuestId)).NamedGuestCount);
        // Preview becomes stale when another writer changes active guest data.
        var stale = await Check(input);
        var changedInvitation = first.Items[0].GuestId;
        await db.Set<Guest>().Where(p => p.ReceptionInvitationId == changedInvitation)
            .ExecuteUpdateAsync(x => x.SetProperty(g => g.FullName, "Đã đổi"));
        var staleResponse = await Send(Commit(input, stale), Guid.NewGuid()); Assert.Equal(HttpStatusCode.Conflict, staleResponse.StatusCode);
        Assert.Contains("PREVIEW_STALE", await staleResponse.Content.ReadAsStringAsync());
        var invalid = await Check(new([new PlanningRow(17, "An").Named(13)])); Assert.Null(invalid.PreviewToken); Assert.Contains(invalid.Errors, x => x.RowNumber == 17);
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
        var scopedResponse = await scoped.PostAsJsonAsync(path + "/check", input);
        Assert.Equal(HttpStatusCode.OK, scopedResponse.StatusCode);
        var restricted = (await scopedResponse.Content.ReadFromJsonAsync<PlanningImportPreview>())!;
        Assert.Contains(restricted.Errors, error => error.RowNumber == 3 && error.Code == "GROUP_OUT_OF_SCOPE");
        Assert.DoesNotContain(restricted.Rows.SelectMany(row => row.Matches), match => match.GuestId == first.Items[1].GuestId);
        using var anonymous = factory.CreateHttpsClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync(path + "/check", input)).StatusCode);
        Assert.Equal(6, await db.Set<ReceptionInvitation>().CountAsync());
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task QuotaOnlyCountsSelectedAndConcurrentCommitIsStale() => ReceptionFixture.WithApi(async (setup, factory) =>
    {
        using var owner = await CoHostPermissionTests.SignIn(factory, "import-quota-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(setup, owner, "import-quota");
        await using var db = await ReceptionFixture.ForWedding(setup, wedding.Id);
        var protection = new EphemeralDataProtectionProvider();
        var store = new GuestPlanningStore(db, new TestQuota(db, 3), protection);
        var input = new PlanningImport([new PlanningRow(2, "Skip 4 suất").Named(4), new PlanningRow(3, "Tạo 2 suất").Named(2)]);
        var preview = await store.CheckImportAsync(wedding.Id, input, default);
        Assert.Equal(3, preview.QuotaRemaining);
        var quotaError = await Assert.ThrowsAsync<ApplicationProblemException>(() => store.ImportAsync(wedding.Id, Guid.NewGuid(), Commit(input, preview), wedding.OwnerUserId, default));
        Assert.Equal("PLAN_LIMIT_REACHED", quotaError.Code);
        Assert.Equal(0, await db.Set<ReceptionInvitation>().CountAsync());
        var result = await store.ImportAsync(wedding.Id, Guid.NewGuid(), Commit(input, preview, 2), wedding.OwnerUserId, default);
        Assert.Equal(2, result.Result!.CreatedGuestCount);
        var next = new PlanningImport([new(8, "Cùng một khách")]);
        var before = await store.CheckImportAsync(wedding.Id, next, default);
        var commit = Commit(next, before);
        async Task<bool> Attempt()
        {
            await using var connection = ReceptionFixture.Scoped(setup, wedding.Id, db.CurrentReceptionId!.Value);
            var worker = new GuestPlanningStore(connection, new TestQuota(connection, 3), protection);
            try { await worker.ImportAsync(wedding.Id, Guid.NewGuid(), commit, wedding.OwnerUserId, default); return true; }
            catch (ApplicationProblemException error) { Assert.Equal("PREVIEW_STALE", error.Code); return false; }
        }
        var outcomes = await Task.WhenAll(Attempt(), Attempt()); Assert.Single(outcomes, x => x);
        Assert.Equal(3, await db.Set<ReceptionInvitation>().SumAsync(x => x.Members.Count(s => s.ArchivedAt == null)));
        var larger = new GuestPlanningStore(db, new TestQuota(db, 10), protection);
        var retryInput = new PlanningImport([new(20, "Retry đồng thời")]);
        var retryBody = Commit(retryInput, await larger.CheckImportAsync(wedding.Id, retryInput, default));
        var sameKey = Guid.NewGuid();
        async Task<PlanningImportOutcome> Retry()
        {
            await using var connection = ReceptionFixture.Scoped(setup, wedding.Id, db.CurrentReceptionId!.Value);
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
        await using var foreignDb = await ReceptionFixture.ForWedding(setup, elsewhere.Id);
        var foreign = new GuestPlanningStore(foreignDb, new TestQuota(foreignDb, 10), protection);
        var foreignError = await Assert.ThrowsAsync<ApplicationProblemException>(() => foreign.ImportAsync(elsewhere.Id, Guid.NewGuid(), fresh, elsewhere.OwnerUserId, default));
        Assert.Equal("PREVIEW_STALE", foreignError.Code);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task MidTransactionFailureRollsBackAndArchivedOrInvalidOldContactsDoNotBlock() => ReceptionFixture.WithApi(async (setup, factory) =>
    {
        using var owner = await CoHostPermissionTests.SignIn(factory, "import-rollback-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(setup, owner, "import-rollback");
        await using var db = await ReceptionFixture.ForWedding(setup, wedding.Id);
        var old = new ReceptionInvitation { Id = Guid.NewGuid(), WeddingId = wedding.Id, PartyName = "Archived", AdditionalGuestAllowance = 1, ArchivedAt = DateTimeOffset.UtcNow };
        var bad = new ReceptionInvitation { Id = Guid.NewGuid(), WeddingId = wedding.Id, PartyName = "Old", AdditionalGuestAllowance = 1 };
        db.AddRange(old, bad);
        db.Add(new Guest { Id = Guid.NewGuid(), WeddingId = wedding.Id, ReceptionInvitationId = bad.Id, InvitationOrder = 1, FullName = "Old", Phone = "invalid old" });
        await db.SaveChangesAsync();
        var existingSlots = await db.Set<Guest>().IgnoreQueryFilters().Select(s => s.Id).OrderBy(id => id).ToArrayAsync();
        var store = new GuestPlanningStore(db, new TestQuota(db, 100), new EphemeralDataProtectionProvider());
        var input = new PlanningImport([new(2, "Archived"), new PlanningRow(3, "New", Phone: "0912345678").Named(2)]);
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
        Assert.Equal(2, successful.Result!.CreatedGroupCount);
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
