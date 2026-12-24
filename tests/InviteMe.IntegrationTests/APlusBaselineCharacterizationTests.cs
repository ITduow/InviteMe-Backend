using System.Net;
using System.Net.Http.Json;
using InviteMe.Application.Features.Billing;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Domain.Guests;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.IntegrationTests;

/// <summary>
/// Sprint 0 (S0.3 &amp; S7.2): Freezes origin/main RSVP behavior (2-step roster + member decisions,
/// invited 2 -> submit 4 and invited 1 -> submit 6 queuing EXTRA_PEOPLE without AUTO_SMALL_PARTY,
/// capacity/quota checks on approve, phase rules, saved-name protection).
/// </summary>
[Trait("Category", "PostgreSQL")]
public sealed class APlusBaselineCharacterizationTests
{

    [PostgreSqlFact]
    public Task RsvpFreezeSpecification_Invited2Submit4AndInvited1Submit6_QueuesExtraPeopleAndChecksQuotaOnApprove() =>
        SchemaV2MigrationTests.InDatabase(async db =>
        {
            await db.Database.MigrateAsync();
            await using var factory = new DatabaseApiFactory(
                db.Database.GetConnectionString()!,
                additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });

            using var owner = await CoHostPermissionTests.SignIn(factory, "s0-rsvp-freeze-owner");
            var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "s0-rsvp-freeze");
            var basePath = $"/api/weddings/{wedding.Id}";

            var reception = await CreateReceptionForBaselineAsync(owner, wedding.Id, "GROOM", "Tiệc ở quê", maxCapacity: 7);
            var recGuestPath = $"{basePath}/receptions/{reception.Id}/guest-planning";

            var invited2 = await CreateGuestAsync(owner, recGuestPath, new CreatePlanningGuest("Nguyễn Văn Minh", ExpectedPeople: 2, Phone: "0901111222").Named());
            var invited1 = await CreateGuestAsync(owner, recGuestPath, new CreatePlanningGuest("Phạm Hoàng Nam", ExpectedPeople: 1, Phone: "0903333444"));

            var tokens = await db.Set<ReceptionInvitation>().IgnoreQueryFilters()
                .Where(x => x.WeddingId == wedding.Id)
                .ToDictionaryAsync(x => x.Id, x => x.InvitationToken!);

            using var guestClient = factory.CreateHttpsClient();

            // 1. Before RSVP opens (NOT_OPEN): member creation & submission are rejected
            var notOpenRes = await guestClient.PostAsJsonAsync(
                $"/api/rsvp/{tokens[invited2.Id]}/members/batch",
                new CreateRsvpMembers([new(Guid.NewGuid(), "Trần Thị Lan")]));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, notOpenRes.StatusCode);

            // 2. Open RSVP window
            var now = DateTimeOffset.UtcNow;
            var currentRec = (await owner.GetFromJsonAsync<ReceptionDto>($"{basePath}/receptions/{reception.Id}"))!;
            await EnsureStatusAsync(
                await owner.PutAsJsonAsync(
                    $"{basePath}/receptions/{reception.Id}/rsvp-window",
                    new SetReceptionRsvp(currentRec.Version, now.AddHours(-1), now.AddDays(5), false)),
                HttpStatusCode.OK);

            // 3. Step 1 (Roster): create 2 companions on invited2 (total 4 people with the 2 already named)
            var hubPath2 = $"/api/rsvp/{tokens[invited2.Id]}";
            var createdMembers2 = await ReadAsync<List<CreatedRsvpMemberDto>>(
                await guestClient.PostAsJsonAsync(
                    hubPath2 + "/members/batch",
                    new CreateRsvpMembers([
                        new(Guid.NewGuid(), "Nguyễn Bé An"),
                        new(Guid.NewGuid(), "Nguyễn Bé Bình")
                    ])));
            Assert.Equal(2, createdMembers2.Count);

            var hub2 = await ReadAsync<RsvpHubDto>(await guestClient.GetAsync(hubPath2 + "/hub"));
            Assert.Single(hub2.Receptions);
            Assert.Equal(4, hub2.KnownCompanions.Count);

            // 4. Step 2: Invited 2 -> Submit 4 ATTENDING while OPEN => 2 confirmed immediately, +2 queued as EXTRA_PEOPLE
            var submit4Attendees = new List<RsvpAttendee>
            {
                new(null, "Attempted Rename Ignored", "ATTENDING", hub2.Receptions[0].Rsvp.Participants[0].GuestId),
                new(null, null, "ATTENDING", hub2.Receptions[0].Rsvp.Participants[1].GuestId)
            };
            submit4Attendees.AddRange(createdMembers2.Select(m => new RsvpAttendee(null, null, "ATTENDING", m.Id)));

            var submit4Res = await guestClient.PostAsJsonAsync(
                $"{hubPath2}/receptions/{invited2.Id}",
                new SubmitRsvp(0, "ATTENDING", 4, Attendees: submit4Attendees, Note: "Gia đình đi đủ", DietaryNote: "1 suất chay"));
            Assert.Equal(HttpStatusCode.Accepted, submit4Res.StatusCode);
            var submit4Dto = (await submit4Res.Content.ReadFromJsonAsync<RsvpDto>())!;
            Assert.Equal(2, submit4Dto.PartySize);
            Assert.NotNull(submit4Dto.PendingRequest);
            Assert.Equal("EXTRA_PEOPLE", submit4Dto.PendingRequest!.Reason);
            Assert.Equal("Nguyễn Văn Minh", submit4Dto.Participants.First(p => p.GuestId == hub2.Receptions[0].Rsvp.Participants[0].GuestId).FullName);

            // Allocation MUST NOT auto-increase before approval (still 2 + 1 = 3 slots used)
            var planBeforeApprove = (await owner.GetFromJsonAsync<WeddingPlanDto>($"{basePath}/plan"))!;
            Assert.Equal(3, planBeforeApprove.Usage.GuestPlaces);

            // 5. Invited 1 -> Submit 6 ATTENDING while OPEN => 1 confirmed, +5 queued as EXTRA_PEOPLE (NO AUTO_SMALL_PARTY!)
            var hubPath1 = $"/api/rsvp/{tokens[invited1.Id]}";
            var createdMembers1 = await ReadAsync<List<CreatedRsvpMemberDto>>(
                await guestClient.PostAsJsonAsync(
                    hubPath1 + "/members/batch",
                    new CreateRsvpMembers(Enumerable.Range(1, 5).Select(i => new CreateRsvpMember(Guid.NewGuid(), $"Bạn Nam {i}")).ToArray())));
            var hub1 = await ReadAsync<RsvpHubDto>(await guestClient.GetAsync(hubPath1 + "/hub"));
            var submit6Attendees = new List<RsvpAttendee> { new(null, null, "ATTENDING", hub1.Receptions[0].Rsvp.Participants[0].GuestId) };
            submit6Attendees.AddRange(createdMembers1.Select(m => new RsvpAttendee(null, null, "ATTENDING", m.Id)));

            var submit6Res = await guestClient.PostAsJsonAsync(
                $"{hubPath1}/receptions/{invited1.Id}",
                new SubmitRsvp(0, "ATTENDING", 6, Attendees: submit6Attendees));
            Assert.Equal(HttpStatusCode.Accepted, submit6Res.StatusCode);
            var submit6Dto = (await submit6Res.Content.ReadFromJsonAsync<RsvpDto>())!;
            Assert.Equal(1, submit6Dto.PartySize);
            Assert.NotNull(submit6Dto.PendingRequest);
            Assert.Equal("EXTRA_PEOPLE", submit6Dto.PendingRequest!.Reason);
            Assert.Equal(3, (await owner.GetFromJsonAsync<WeddingPlanDto>($"{basePath}/plan"))!.Usage.GuestPlaces);

            // 6. Approving invited2 (+2 => total allocated becomes 5 <= MaxCapacity 7) succeeds
            var approved4 = await ReadAsync<RsvpDto>(
                await owner.PostAsync($"{basePath}/receptions/{reception.Id}/rsvps/requests/{submit4Dto.PendingRequest.Id}/approve", null));
            Assert.Equal(4, approved4.PartySize);
            Assert.Null(approved4.PendingRequest);
            Assert.Equal(5, (await owner.GetFromJsonAsync<WeddingPlanDto>($"{basePath}/plan"))!.Usage.GuestPlaces);

            // 7. Approving invited1 (+5 => total allocated would become 10 > MaxCapacity 7) MUST fail capacity check!
            var overCapApprove = await owner.PostAsync(
                $"{basePath}/receptions/{reception.Id}/rsvps/requests/{submit6Dto.PendingRequest.Id}/approve",
                null);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, overCapApprove.StatusCode);
            Assert.Equal(5, (await owner.GetFromJsonAsync<WeddingPlanDto>($"{basePath}/plan"))!.Usage.GuestPlaces);

            // 8. Lock invitation RSVP -> subsequent guest edit queues RSVP_LOCKED pending request without overwriting confirmed 4
            await EnsureStatusAsync(
                await owner.PutAsJsonAsync(
                    $"{basePath}/receptions/{reception.Id}/rsvps/locks",
                    new LockRsvps(true, [invited2.Id])),
                HttpStatusCode.OK);

            var lockedEditRes = await guestClient.PutAsJsonAsync(
                $"{hubPath2}/receptions/{invited2.Id}",
                new SubmitRsvp(approved4.Version, "DECLINED", Attendees: []));
            Assert.Equal(HttpStatusCode.Accepted, lockedEditRes.StatusCode);
            var lockedEditDto = (await lockedEditRes.Content.ReadFromJsonAsync<RsvpDto>())!;
            Assert.Equal(4, lockedEditDto.PartySize);
            Assert.NotNull(lockedEditDto.PendingRequest);
        });

    private static async Task<ReceptionDto> CreateReceptionForBaselineAsync(
        HttpClient owner,
        Guid weddingId,
        string legacyType,
        string name,
        int maxCapacity)
    {
        var response = await owner.PostAsJsonAsync(
            $"/api/weddings/{weddingId}/receptions",
            new { type = legacyType, name, maxCapacity, defaultPartySlots = 2 });
        return await ReadAsync<ReceptionDto>(response);
    }

    private static async Task<PlanningGuestDto> CreateGuestAsync(HttpClient owner, string baseGuestPath, CreatePlanningGuest input)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, baseGuestPath + "/guests")
        {
            Content = JsonContent.Create(input)
        };
        req.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return await ReadAsync<PlanningGuestDto>(await owner.SendAsync(req));
    }

    private static async Task EnsureStatusAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        Assert.True(response.StatusCode == expected, $"Expected {(int)expected}, got {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }
}
