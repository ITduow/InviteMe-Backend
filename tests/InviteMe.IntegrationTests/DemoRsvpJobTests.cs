using System.Net;
using System.Net.Http.Json;
using InviteMe.Application.Features.Gifts;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Domain.Gifts;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Rsvps;
using InviteMe.Infrastructure.Rsvps;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.IntegrationTests;

public sealed class DemoRsvpJobTests
{
    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task DemoIsAlwaysAvailableButOnlyToTheWeddingOwner() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration:
            new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true", ["DemoRsvp:Enabled"] = "false" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "always-demo-owner");
        using var outsider = await CoHostPermissionTests.SignIn(factory, "always-demo-outsider");
        foreach (var name in new[] { "always-demo-one", "always-demo-two" })
        {
            var wedding = await CoHostPermissionTests.CreateWedding(db, owner, name);
            var receptionResponse = await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new { type = "JOINT" });
            Assert.Equal(HttpStatusCode.Created, receptionResponse.StatusCode);
            var reception = (await receptionResponse.Content.ReadFromJsonAsync<ReceptionDto>())!;
            var path = $"/api/weddings/{wedding.Id}/receptions/{reception.Id}/demo-rsvp";
            var response = await owner.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("NOT_STARTED", (await response.Content.ReadFromJsonAsync<DemoRsvpProgress>())!.Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await outsider.GetAsync(path)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await outsider.PostAsJsonAsync(path, new StartDemoRsvp())).StatusCode);
        }
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task DemoAnswersEveryInvitationAndRerunDoesNotDuplicateCashGifts() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration:
            new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "demo-rsvp-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "demo-rsvp");
        var receptionResponse = await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new { type = "JOINT" });
        Assert.Equal(HttpStatusCode.Created, receptionResponse.StatusCode);
        var reception = (await receptionResponse.Content.ReadFromJsonAsync<ReceptionDto>())!;
        var root = $"/api/weddings/{wedding.Id}/receptions/{reception.Id}";
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PostAsJsonAsync(root + "/demo-rsvp", new StartDemoRsvp(0.02))).StatusCode);
        using var outsider = await CoHostPermissionTests.SignIn(factory, "demo-rsvp-outsider");
        Assert.Equal(HttpStatusCode.Forbidden, (await outsider.PostAsJsonAsync(root + "/demo-rsvp", new StartDemoRsvp(0.02))).StatusCode);
        for (var i = 0; i < 20; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, root + "/guest-planning/guests")
                { Content = JsonContent.Create(new CreatePlanningGuest($"Demo guest {i}", ExpectedPeople: 2)) };
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            Assert.Equal(HttpStatusCode.Created, (await owner.SendAsync(request)).StatusCode);
        }
        var path = root + "/demo-rsvp";
        // The demo must respect the reception-wide window, not just individual invitation locks.
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PostAsJsonAsync(path, new StartDemoRsvp(0.02))).StatusCode);
        var opened = await owner.PutAsJsonAsync(root + "/rsvp-window", new SetReceptionRsvp(reception.Version, DateTimeOffset.UtcNow, null, false));
        Assert.Equal(HttpStatusCode.OK, opened.StatusCode);
        reception = (await opened.Content.ReadFromJsonAsync<ReceptionDto>())!;
        Assert.Equal(HttpStatusCode.Accepted, (await owner.PostAsJsonAsync(path, new StartDemoRsvp(0.02))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PostAsJsonAsync(path, new StartDemoRsvp(0.02))).StatusCode);
        var first = await Wait(owner, path);
        Assert.Equal((20, 1, 20, 0, 12, 12), (first.Total, first.DeclinedTarget, first.Processed, first.Failed, first.GiftTarget, first.GiftSucceeded));
        var responses = await db.Set<RsvpResponse>().IgnoreQueryFilters().AsNoTracking().Where(x => x.WeddingId == wedding.Id).ToListAsync();
        Assert.Equal(19, responses.Count(x => x.Status == "ATTENDING"));
        Assert.True(responses.Where(x => x.Status == "ATTENDING").Count(x => x.ConfirmedPartySize == 2) >= 14);
        Assert.Single(responses, x => x.Status == "DECLINED");
        var gifts = await db.Set<Gift>().IgnoreQueryFilters().AsNoTracking().Where(x => x.WeddingId == wedding.Id).ToListAsync();
        Assert.Equal(12, gifts.Count);
        Assert.All(gifts, x => { Assert.Equal(Gift.Cash, x.Method); Assert.Equal(Gift.Paid, x.Status); });
        Assert.Equal(HttpStatusCode.Accepted, (await owner.PostAsJsonAsync(path, new StartDemoRsvp(0.02))).StatusCode);
        Assert.Equal("COMPLETED", (await Wait(owner, path)).Status);
        Assert.Equal(12, await db.Set<Gift>().IgnoreQueryFilters().CountAsync(x => x.WeddingId == wedding.Id));
        var closed = await owner.PutAsJsonAsync(root + "/rsvp-window", new SetReceptionRsvp(reception.Version, reception.RsvpOpensAt, null, true));
        Assert.Equal(HttpStatusCode.OK, closed.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PostAsJsonAsync(path, new StartDemoRsvp(0.02))).StatusCode);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task DemoSkipsExistingRealResponsesNewGuestsCanBeFilledOnRerunAndSharedMultiReceptionTokensSucceed() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration:
            new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "demo-skip-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "demo-skip");

        var rec1Res = await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new { type = "GROOM" });
        var rec2Res = await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new { type = "BRIDE" });
        Assert.Equal(HttpStatusCode.Created, rec1Res.StatusCode);
        Assert.Equal(HttpStatusCode.Created, rec2Res.StatusCode);
        var rec1 = (await rec1Res.Content.ReadFromJsonAsync<ReceptionDto>())!;
        var rec2 = (await rec2Res.Content.ReadFromJsonAsync<ReceptionDto>())!;

        var root1 = $"/api/weddings/{wedding.Id}/receptions/{rec1.Id}";
        var root2 = $"/api/weddings/{wedding.Id}/receptions/{rec2.Id}";
        await owner.PutAsJsonAsync(root1 + "/rsvp-window", new SetReceptionRsvp(rec1.Version, DateTimeOffset.UtcNow, null, false));
        await owner.PutAsJsonAsync(root2 + "/rsvp-window", new SetReceptionRsvp(rec2.Version, DateTimeOffset.UtcNow, null, false));

        var createdGuests = new List<PlanningGuestDto>();
        for (var i = 0; i < 6; i++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, root1 + "/guest-planning/guests")
                { Content = JsonContent.Create(new CreatePlanningGuest($"Skip test guest {i}", ExpectedPeople: 2)) };
            req.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            var created = await owner.SendAsync(req);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var dto = (await created.Content.ReadFromJsonAsync<PlanningGuestDto>())!;
            createdGuests.Add(dto);
        }
        var createdIds = createdGuests.Select(g => g.Id).ToList();

        // Guest 0 submits a real RSVP response via their personal guest link and has a real gift recorded before demo runs.
        var guest0Token = createdGuests[0].InvitationPath!.Split('/')[^1];
        using var anonClient = factory.CreateClient();
        var realSubmit = await anonClient.PostAsJsonAsync($"/api/rsvp/{guest0Token}",
            new SubmitRsvp(0, "DECLINED", null, "Bận công tác thật", null));
        Assert.Equal(HttpStatusCode.Created, realSubmit.StatusCode);

        using (var realGiftReq = new HttpRequestMessage(HttpMethod.Post, $"/api/weddings/{wedding.Id}/gifts")
            { Content = JsonContent.Create(new RecordGift(Gift.Cash, 1_500_000, createdIds[0], Message: "Tiền mừng thật")) })
        {
            realGiftReq.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            Assert.Equal(HttpStatusCode.Created, (await owner.SendAsync(realGiftReq)).StatusCode);
        }

        // Guest 1 is individually locked before demo runs.
        var lockRes = await owner.PutAsJsonAsync(root1 + "/rsvps/locks", new LockRsvps(true, [createdIds[1]]));
        Assert.Equal(HttpStatusCode.OK, lockRes.StatusCode);

        // Guest 2 shares a multi-reception Party.InvitationToken (ReceptionInvitation.InvitationToken = null) across rec1 and rec2.
        var guest2 = await db.Set<InviteMe.Domain.Guests.ReceptionInvitation>().IgnoreQueryFilters()
            .Include(x => x.Party).SingleAsync(x => x.Id == createdIds[2]);
        guest2.InvitationToken = null;
        var siblingInRec2 = new InviteMe.Domain.Guests.ReceptionInvitation
        {
            Id = Guid.NewGuid(),
            WeddingId = wedding.Id,
            PartyId = guest2.PartyId,
            InvitationToken = null
        };
        siblingInRec2.Resize(1);
        db.Add(siblingInRec2);
        db.Entry(siblingInRec2).Property("ReceptionId").CurrentValue = rec2.Id;
        await db.SaveChangesAsync();

        var demoPath = root1 + "/demo-rsvp";
        var start1 = await owner.PostAsJsonAsync(demoPath, new StartDemoRsvp(0.0));
        Assert.Equal(HttpStatusCode.Accepted, start1.StatusCode);
        var done1 = await Wait(owner, demoPath);
        Assert.Equal(4, done1.Total);
        Assert.Equal(4, done1.Processed);
        Assert.Equal(0, done1.Failed);
        Assert.Equal(2, done1.Skipped);

        // Real guest 0 response is untouched, locked guest 1 remains unanswered, and rec2 sibling remains unanswered.
        var rsvp0 = await db.Set<RsvpResponse>().IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.GuestId == createdIds[0]);
        Assert.Equal("DECLINED", rsvp0.Status);
        Assert.Equal("Bận công tác thật", rsvp0.Note);
        Assert.False(await db.Set<RsvpResponse>().IgnoreQueryFilters().AnyAsync(x => x.GuestId == createdIds[1]));
        Assert.False(await db.Set<RsvpResponse>().IgnoreQueryFilters().AnyAsync(x => x.GuestId == siblingInRec2.Id));
        // Only the 1 real guest response created an in-app bell notification; the 4 demo responses created 0.
        Assert.Equal(1, await db.Notifications.AsNoTracking().CountAsync(x => x.WeddingId == wedding.Id));

        // Add 2 new unanswered guests after the first demo run and rerun demo: only the 2 new guests are filled!
        for (var i = 6; i < 8; i++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, root1 + "/guest-planning/guests")
                { Content = JsonContent.Create(new CreatePlanningGuest($"Late added guest {i}", ExpectedPeople: 2)) };
            req.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            Assert.Equal(HttpStatusCode.Created, (await owner.SendAsync(req)).StatusCode);
        }
        var start2 = await owner.PostAsJsonAsync(demoPath, new StartDemoRsvp(0.0));
        Assert.Equal(HttpStatusCode.Accepted, start2.StatusCode);
        var done2 = await Wait(owner, demoPath);
        Assert.Equal(2, done2.Total);
        Assert.Equal(2, done2.Processed);
        Assert.Equal(0, done2.Failed);
        Assert.Equal(6, done2.Skipped);
        Assert.Equal(1, await db.Notifications.AsNoTracking().CountAsync(x => x.WeddingId == wedding.Id));

        // Reset demo data removes ONLY demo responses, demo histories, demo dietary notes, and demo gifts while keeping real guest data intact.
        using var outsider = await CoHostPermissionTests.SignIn(factory, "demo-reset-outsider");
        Assert.Equal(HttpStatusCode.Forbidden, (await outsider.DeleteAsync(demoPath)).StatusCode);

        var resetRes = await owner.DeleteAsync(demoPath);
        Assert.Equal(HttpStatusCode.OK, resetRes.StatusCode);
        var resetState = (await resetRes.Content.ReadFromJsonAsync<DemoRsvpProgress>())!;
        Assert.Equal("NOT_STARTED", resetState.Status);

        var remainingRsvps = await db.Set<RsvpResponse>().IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.WeddingId == wedding.Id).ToListAsync();
        var preservedRsvp = Assert.Single(remainingRsvps);
        Assert.Equal(createdIds[0], preservedRsvp.GuestId);
        Assert.Equal("DECLINED", preservedRsvp.Status);
        Assert.Equal("Bận công tác thật", preservedRsvp.Note);

        var remainingGifts = await db.Set<Gift>().IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.WeddingId == wedding.Id).ToListAsync();
        var preservedGift = Assert.Single(remainingGifts);
        Assert.Equal(createdIds[0], preservedGift.GuestId);
        Assert.Equal("Tiền mừng thật", preservedGift.Message);
        Assert.Equal(1_500_000, preservedGift.AmountReceived);

        var resetDemoSlots = await db.Set<InvitationSlot>().IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.InvitationId == createdIds[3] && s.ArchivedAt == null)
            .OrderBy(s => s.Position).ToListAsync();
        Assert.Equal(2, resetDemoSlots.Count);
        Assert.Equal("PENDING", resetDemoSlots[0].AttendanceStatus);
        Assert.Equal("PRIMARY", resetDemoSlots[0].Role);
        Assert.Equal("PENDING", resetDemoSlots[1].AttendanceStatus);
        Assert.Equal("UNASSIGNED", resetDemoSlots[1].Role);
        Assert.Null(resetDemoSlots[1].ParticipantId);
        Assert.False(await db.Set<SlotDietaryNote>().AsNoTracking()
            .AnyAsync(n => n.Note == "Ăn chay (dữ liệu demo)"));
        Assert.True(await db.AuditLogs.AsNoTracking()
            .AnyAsync(a => a.WeddingId == wedding.Id && a.Action == "DEMO_RSVP_RESET"));

        // Running demo again after reset succeeds cleanly from scratch on all 6 eligible invitations.
        var start3 = await owner.PostAsJsonAsync(demoPath, new StartDemoRsvp(0.0, DefaultGiftAmount: 800_000));
        Assert.Equal(HttpStatusCode.Accepted, start3.StatusCode);
        var done3 = await Wait(owner, demoPath);
        Assert.Equal(6, done3.Total);
        Assert.Equal(6, done3.Processed);
        Assert.Equal(0, done3.Failed);
        Assert.Equal(2, done3.Skipped);
        Assert.Equal(7, await db.Set<RsvpResponse>().IgnoreQueryFilters().CountAsync(x => x.WeddingId == wedding.Id));
        Assert.Contains(await db.Set<Gift>().IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.WeddingId == wedding.Id && x.Message == DemoRsvpJob.Marker).ToListAsync(),
            g => g.AmountReceived == 800_000);
    });

    private static async Task<DemoRsvpProgress> Wait(HttpClient client, string path)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (true)
        {
            var state = (await client.GetFromJsonAsync<DemoRsvpProgress>(path, timeout.Token))!;
            if (state.Status is not ("QUEUED" or "RUNNING"))
            {
                Assert.True(state.Status == "COMPLETED", $"{state.Status}: {state.ErrorCode}");
                return state;
            }
            await Task.Delay(250, timeout.Token);
        }
    }
}

