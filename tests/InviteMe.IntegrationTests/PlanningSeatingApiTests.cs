using System.Net;
using System.Net.Http.Json;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Seating.Planning;
using InviteMe.Application.Features.Identity.Accounts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace InviteMe.IntegrationTests;

public sealed class PlanningSeatingApiTests
{
    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task TwoHostsMoveGroupsAndPlacesAtomicallyWithVersionAndPermissionChecks() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = ReceptionFixture.Api(db);
        using var a = await CoHostPermissionTests.SignIn(factory, "seat-owner");
        using var b = await CoHostPermissionTests.SignIn(factory, "seat-editor");
        using var viewer = await CoHostPermissionTests.SignIn(factory, "seat-viewer");
        var wedding = await CoHostPermissionTests.CreateWedding(db, a, "seating-test");
        await CoHostPermissionTests.AddCoHostAsync(a, b, wedding.Id, "SEATING_VIEW", "SEATING_EDIT");
        await CoHostPermissionTests.AddCoHostAsync(a, viewer, wedding.Id, "SEATING_VIEW");

        var policy = await ReceptionFixture.Add(db, wedding);
        var root = $"/api/weddings/{wedding.Id}/receptions/{policy.ReceptionId}/guest-planning";
        using var import = new HttpRequestMessage(HttpMethod.Post, root + "/imports") { Content = JsonContent.Create(new PlanningImport([new PlanningRow(2, "Bác An").Named(4), new PlanningRow(3, "Hoa").Named(2)])) };
        import.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Created, (await a.SendCheckedImportAsync(import)).StatusCode);
        var url = root + "/seating-plan";
        var plan = (await a.GetFromJsonAsync<PlanningSeatingDto>(url))!;
        Assert.Equal(0, plan.Version); Assert.Empty(plan.Assignments); Assert.Equal(6, plan.Places.Count);
        async Task<PlanningSeatingDto> Change(ChangePlanningSeating change, HttpClient? client = null)
        {
            var result = await (client ?? a).PatchAsJsonAsync(url, change);
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
            return (await result.Content.ReadFromJsonAsync<PlanningSeatingDto>())!;
        }
        plan = await Change(new(0, "CREATE_TABLE", Name: "Bàn 1", Capacity: 4));
        plan = await Change(new(plan.Version, "CREATE_TABLE", Name: "Bàn 2", Capacity: 2));
        var table1 = plan.Tables.Single(t => t.Name == "Bàn 1").Id; var table2 = plan.Tables.Single(t => t.Name == "Bàn 2").Id;
        var guest = plan.Guests.Single(g => g.RecipientName.StartsWith("Bác An")).Id;
        var group = plan.Places.Where(p => p.ReceptionInvitationId == guest).Select(p => p.Id).ToArray();
        plan = await Change(new(plan.Version, "MOVE_PLACES", table1, GuestIds: group));
        Assert.Equal(4, plan.Assignments.Count); Assert.All(plan.Places, p => Assert.NotNull(p.Person));
        Assert.Equal(4, (await b.GetFromJsonAsync<PlanningSeatingDto>(url))!.Assignments.Count);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await b.PatchAsJsonAsync(url, new ChangePlanningSeating(plan.Version, "MOVE_PLACES", table2, GuestIds: group))).StatusCode);
        Assert.Equal(plan.Version, (await a.GetFromJsonAsync<PlanningSeatingDto>(url))!.Version);
        plan = await Change(new(plan.Version, "MOVE_PLACES", table2, GuestIds: [group[0]], SeatNumber: 2), b);
        Assert.Contains(plan.Assignments, x => x.GuestId == group[0] && x.TableId == table2 && x.SeatNumber == 2);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await a.PatchAsJsonAsync(url, new ChangePlanningSeating(plan.Version, "MOVE_PLACES", table2, GuestIds: [group[1]], SeatNumber: 2))).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await a.PatchAsJsonAsync(url, new ChangePlanningSeating(plan.Version, "UPDATE_TABLE", table2, Name: "Bàn 2", Capacity: 1))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PatchAsJsonAsync(url, new ChangePlanningSeating(plan.Version, "MOVE_PLACES", GuestIds: [group[0]]))).StatusCode);
        var race = await Task.WhenAll(a.PatchAsJsonAsync(url, new ChangePlanningSeating(plan.Version, "MOVE_PLACES", GuestIds: [group[0]])),
            b.PatchAsJsonAsync(url, new ChangePlanningSeating(plan.Version, "MOVE_PLACES", GuestIds: [group[1]])));
        Assert.Single(race, x => x.StatusCode == HttpStatusCode.OK); Assert.Single(race, x => x.StatusCode == HttpStatusCode.Conflict);
        plan = (await a.GetFromJsonAsync<PlanningSeatingDto>(url))!;
        var other = await CoHostPermissionTests.CreateWedding(db, a, "seating-other");
        var otherPolicy = await ReceptionFixture.Add(db, other);
        var otherUrl = $"/api/weddings/{other.Id}/receptions/{otherPolicy.ReceptionId}/guest-planning/seating-plan";
        Assert.Equal(HttpStatusCode.NotFound, (await a.PatchAsJsonAsync(otherUrl, new ChangePlanningSeating(0, "MOVE_PLACES", table1, GuestIds: [group[0]]))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PatchAsJsonAsync(url, new ChangePlanningSeating(plan.Version, "MOVE_PLACES", table1, GuestIds: [group[0], group[0]]))).StatusCode);
        var all = plan.Assignments.Select(x => x.GuestId).ToArray();
        var leases = factory.Services.GetRequiredService<ISeatingDragLeaseService>();
        var ownerId = (await a.GetFromJsonAsync<AccountDto>("/api/auth/me"))!.Id;
        var lease = leases.Acquire(wedding.Id, ownerId, "owner-tab", "Owner", all, policy.ReceptionId);
        Assert.Equal(HttpStatusCode.Conflict, (await b.PatchAsJsonAsync(url,
            new ChangePlanningSeating(plan.Version, "MOVE_PLACES", GuestIds: all))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await b.PatchAsJsonAsync(url,
            new ChangePlanningSeating(plan.Version, "MOVE_PLACES", GuestIds: all, DragToken: lease.Token))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await a.PatchAsJsonAsync(url,
            new ChangePlanningSeating(plan.Version, "UPDATE_TABLE", table1, Name: "Bàn 1", Capacity: 4))).StatusCode);

        plan = await Change(new(plan.Version, "MOVE_PLACES", GuestIds: all, DragToken: lease.Token));
        leases.Release(wedding.Id, lease.Token, ownerId, "owner-tab", policy.ReceptionId);
        Assert.Empty(plan.Assignments);
        plan = await Change(new(plan.Version, "MOVE_PLACES", table2, GuestIds: [group[0]]));
        plan = await Change(new(plan.Version, "MOVE_PLACES", table1, GuestIds: [group[1]]));
        var placesBeforeDelete = plan.Places.Select(p => p.Id).Order().ToArray();
        var guestsBeforeDelete = plan.Guests.Select(g => g.Id).Order().ToArray();
        var deleteVersion = plan.Version;
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PatchAsJsonAsync(url,
            new ChangePlanningSeating(deleteVersion, "DELETE_TABLE", table2))).StatusCode);
        var deleteLease = leases.Acquire(wedding.Id, ownerId, "delete-tab", "Owner", [group[0]], policy.ReceptionId);
        Assert.Equal(HttpStatusCode.Conflict, (await b.PatchAsJsonAsync(url,
            new ChangePlanningSeating(deleteVersion, "DELETE_TABLE", table2))).StatusCode);
        leases.Release(wedding.Id, deleteLease.Token, ownerId, "delete-tab", policy.ReceptionId);
        plan = await Change(new(deleteVersion, "DELETE_TABLE", table2));
        Assert.Equal(deleteVersion + 1, plan.Version);
        Assert.DoesNotContain(plan.Assignments, x => x.GuestId == group[0]);
        Assert.Contains(plan.Assignments, x => x.GuestId == group[1] && x.TableId == table1);
        Assert.Equal(placesBeforeDelete, plan.Places.Select(p => p.Id).Order().ToArray());
        Assert.Equal(guestsBeforeDelete, plan.Guests.Select(g => g.Id).Order().ToArray());
        Assert.Equal(HttpStatusCode.Conflict, (await a.PatchAsJsonAsync(url,
            new ChangePlanningSeating(deleteVersion, "DELETE_TABLE", table1))).StatusCode);
        Assert.Single(plan.Tables);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task CreationFillsSlotsWithoutMovingExistingTables() => CoHostPermissionTests.WithApi(async (db, factory) =>
    {
        using var owner = await CoHostPermissionTests.SignIn(factory, "slot-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "slot-creation");
        var url = $"/api/weddings/{wedding.Id}/guest-planning/seating-plan";
        var response = await owner.PatchAsJsonAsync(url, new ChangePlanningSeating(0, "CREATE_TABLE", Name: "First", Capacity: 10, Side: "GROOM", Row: 1, Column: 2));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var first = (await response.Content.ReadFromJsonAsync<PlanningSeatingDto>())!;
        var original = Assert.Single(first.Tables);
        Assert.Equal(("GROOM", 1, 2), (original.Side, original.Row, original.Column));

        response = await owner.PatchAsJsonAsync(url, new ChangePlanningSeating(first.Version, "CREATE_TABLES", Capacity: 10, TableCount: 2, Side: "GROOM"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var plan = (await response.Content.ReadFromJsonAsync<PlanningSeatingDto>())!;
        Assert.Equal(3, plan.Tables.Count);
        Assert.Equal(original, plan.Tables.Single(t => t.Id == original.Id));
        Assert.Contains(plan.Tables, t => t.Side == "GROOM" && t.Row == 1 && t.Column == 1);
        Assert.Contains(plan.Tables, t => t.Side == "GROOM" && t.Row == 2 && t.Column == 1);

        response = await owner.PatchAsJsonAsync(url, new ChangePlanningSeating(plan.Version, "CREATE_TABLE", Name: "Collision", Capacity: 10, Side: "GROOM", Row: 1, Column: 2));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        response = await owner.PatchAsJsonAsync(url, new ChangePlanningSeating(plan.Version, "CREATE_TABLE", Name: "Outside", Capacity: 10, Side: "GROOM", Row: 1, Column: 3));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var unchanged = (await owner.GetFromJsonAsync<PlanningSeatingDto>(url))!;
        Assert.Equal(plan.Version, unchanged.Version);
        Assert.Equal(3, unchanged.Tables.Count);
        Assert.Empty(unchanged.Assignments);

        response = await owner.PatchAsJsonAsync(url, new ChangePlanningSeating(plan.Version, "CREATE_TABLE", Name: "Bride", Capacity: 10, Side: "BRIDE", Row: 1, Column: 2));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task PartyFollowsAnchorSkipsOccupiedSeatsAndWrapsWithoutPartialWrites() => ReceptionFixture.WithApi(async (db, factory) =>
    {
        using var owner = await CoHostPermissionTests.SignIn(factory, "party-anchor-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "party-anchor");
        var policy = await ReceptionFixture.Add(db, wedding);
        var root = $"/api/weddings/{wedding.Id}/receptions/{policy.ReceptionId}/guest-planning";
        using var import = new HttpRequestMessage(HttpMethod.Post, root + "/imports")
        {
            Content = JsonContent.Create(new PlanningImport([new PlanningRow(2, "Party").Named(2), new(3, "Other")]))
        };
        import.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Created, (await owner.SendCheckedImportAsync(import)).StatusCode);
        var url = root + "/seating-plan";
        var plan = (await owner.GetFromJsonAsync<PlanningSeatingDto>(url))!;
        async Task Change(ChangePlanningSeating change)
        {
            var response = await owner.PatchAsJsonAsync(url, change);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            plan = (await response.Content.ReadFromJsonAsync<PlanningSeatingDto>())!;
        }
        await Change(new(plan.Version, "CREATE_TABLE", Name: "Table", Capacity: 10));
        var table = Assert.Single(plan.Tables).Id;
        var guest = plan.Guests.Single(g => g.RecipientName.StartsWith("Party")).Id;
        var party = plan.Places.Where(p => p.ReceptionInvitationId == guest).OrderBy(p => p.Position).Select(p => p.Id).ToArray();
        var other = plan.Places.Single(p => p.ReceptionInvitationId != guest).Id;
        await Change(new(plan.Version, "MOVE_PLACES", table, GuestIds: [other], SeatNumber: 5));
        foreach (var (anchor, expected) in new[] { (4, new[] { 4, 6 }), (7, new[] { 7, 8 }), (10, new[] { 10, 1 }) })
        {
            await Change(new(plan.Version, "MOVE_PLACES", table, GuestIds: party, SeatNumber: anchor));
            Assert.Equal(expected, party.Select(id => plan.Assignments.Single(a => a.GuestId == id).SeatNumber).ToArray());
            Assert.Equal(5, plan.Assignments.Single(a => a.GuestId == other).SeatNumber);
            var reopened = (await owner.GetFromJsonAsync<PlanningSeatingDto>(url))!;
            Assert.Equal(expected, party.Select(id => reopened.Assignments.Single(a => a.GuestId == id).SeatNumber).ToArray());
        }
        var before = plan;
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await owner.PatchAsJsonAsync(url,
            new ChangePlanningSeating(plan.Version, "MOVE_PLACES", table, GuestIds: party, SeatNumber: 5))).StatusCode);
        plan = (await owner.GetFromJsonAsync<PlanningSeatingDto>(url))!;
        Assert.Equal(before.Version, plan.Version);
        Assert.Equal(before.Assignments.OrderBy(a => a.GuestId), plan.Assignments.OrderBy(a => a.GuestId));
        await Change(new(plan.Version, "CREATE_TABLE", Name: "Small", Capacity: 2));
        var small = plan.Tables.Single(t => t.Name == "Small").Id;
        await Change(new(plan.Version, "MOVE_PLACES", small, GuestIds: [other]));
        before = plan;
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await owner.PatchAsJsonAsync(url,
            new ChangePlanningSeating(plan.Version, "MOVE_PLACES", small, GuestIds: party, SeatNumber: 2))).StatusCode);
        plan = (await owner.GetFromJsonAsync<PlanningSeatingDto>(url))!;
        Assert.Equal(before.Version, plan.Version);
        Assert.Equal(before.Assignments.OrderBy(a => a.GuestId), plan.Assignments.OrderBy(a => a.GuestId));
    });
}
