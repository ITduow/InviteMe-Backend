using System.Net;
using System.Net.Http.Json;
using InviteMe.Application.Features.Gifts;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Domain.CheckIn;
using InviteMe.Domain.Gifts;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Seating;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.IntegrationTests;

[Trait("Category", "PostgreSQL")]
public sealed class PlanDRsvpPlusOneTests
{
    [PostgreSqlFact]
    public Task Bug02MultiSubmitOverridePrecedenceAndModeMatrixEnforceSingleSourceLimit() =>
        SchemaV2MigrationTests.InDatabase(async db =>
        {
            await db.Database.MigrateAsync();
            await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!,
                additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
            using var owner = await CoHostPermissionTests.SignIn(factory, "plan-d-bug02");
            var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "plan-d-bug02");
            var reception = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions",
                new CreateReception("Tiệc Plan D", MaxCapacity: 100)));
            var route = $"/api/weddings/{wedding.Id}/receptions/{reception.Id}";
            var planning = route + "/guest-planning";

            // Set reception default = 2, allow extra requests = true
            var initialSettings = await Read<RsvpSettingsDto>(await owner.GetAsync(route + "/rsvp-settings"));
            var savedSettings = await Read<RsvpSettingsDto>(await owner.PutAsJsonAsync(route + "/rsvp-settings",
                new SaveRsvpSettings(initialSettings.Version, DefaultAdditionalGuestLimit: 2, AllowAdditionalGuestRequests: true)));
            Assert.Equal((2, true, 0), (savedSettings.DefaultAdditionalGuestLimit, savedSettings.AllowAdditionalGuestRequests, savedSettings.OverrideInvitationCount));

            // Create party A with explicit Override = 1 (lower than reception default 2 -> fixes BUG-02!)
            var partyA = await CreateGuest(owner, planning, new CreatePlanningGuest("Nguyễn Văn An", AdditionalGuestLimitOverride: 1));
            // Create party B inheriting reception default (Override = null -> inherits 2)
            var partyB = await CreateGuest(owner, planning, new CreatePlanningGuest("Trần Thị Bình"));

            // Settings should report 1 overridden invitation sample for banner UX (Rule 1A)
            var withOverrides = await Read<RsvpSettingsDto>(await owner.GetAsync(route + "/rsvp-settings"));
            Assert.Equal(1, withOverrides.OverrideInvitationCount);
            Assert.Equal(("Nguyễn Văn An", 1), (Assert.Single(withOverrides.OverrideSamples!).RecipientName, withOverrides.OverrideSamples![0].AdditionalGuestLimitOverride));

            await ReceptionRsvpFixture.Open(owner, wedding.Id, reception.Id);
            var invA = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Include(x => x.Members).AsNoTracking().SingleAsync(i => i.Id == partyA.Id);
            var invB = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Include(x => x.Members).AsNoTracking().SingleAsync(i => i.Id == partyB.Id);
            var hostGuestA = Assert.Single(invA.Members);
            var hostGuestB = Assert.Single(invB.Members);

            using var guestClient = factory.CreateHttpsClient();
            var pathA = $"/api/rsvp/{invA.InvitationToken}/receptions/{invA.Id}";

            // BUG-02 regression: Submit #1 adds 1 companion -> auto-added as GUEST_PLUS_ONE
            var r1 = await Read<RsvpDto>(await guestClient.PostAsJsonAsync(pathA, new SubmitRsvp(0, "ATTENDING", Attendees: [
                new(hostGuestA.Id, null, "ATTENDING", hostGuestA.Id),
                new(null, "Bạn Một", "ATTENDING")
            ])));
            Assert.Equal(2, r1.PartySize);
            Assert.Equal((1, 1, 1, 0), (r1.AdditionalGuestLimitOverride, r1.EffectiveAdditionalGuestLimit, r1.UsedAdditionalGuestCount, r1.RemainingAdditionalGuestCount));
            var plusOneA = Assert.Single(r1.Participants, p => p.FullName == "Bạn Một");
            Assert.Equal(GuestOrigin.GuestPlusOne, plusOneA.Origin);
            Assert.True(plusOneA.CanGuestEditName);
            Assert.True(plusOneA.CanGuestRemove);

            // Submit #2 tries to add 2nd companion -> MUST be queued (NOT auto-approved by reception default 2!)
            var r2Resp = await guestClient.PutAsJsonAsync(pathA, new SubmitRsvp(r1.Version, "ATTENDING", Attendees: [
                new(hostGuestA.Id, null, "ATTENDING", hostGuestA.Id),
                new(plusOneA.Id, null, "ATTENDING", plusOneA.Id),
                new(null, "Bạn Hai", "ATTENDING")
            ]));
            Assert.Equal(HttpStatusCode.Accepted, r2Resp.StatusCode);
            var r2 = (await r2Resp.Content.ReadFromJsonAsync<RsvpDto>())!;
            Assert.Equal("EXTRA_PEOPLE", r2.PendingRequest?.Reason);
            Assert.Equal(1, r2.PendingAdditionalGuestCount);
            Assert.Equal(2, await db.Set<Guest>().CountAsync(g => g.ReceptionInvitationId == invA.Id && g.ArchivedAt == null));

            // Host approves Bạn Hai -> created with Origin = HOST_APPROVED_EXTRA
            var approved = await Read<RsvpDto>(await owner.PostAsync(route + $"/rsvps/requests/{r2.PendingRequest!.Id}/approve", null));
            var approvedExtra = Assert.Single(approved.Participants, p => p.FullName == "Bạn Hai");
            Assert.Equal(GuestOrigin.HostApprovedExtra, approvedExtra.Origin);
            Assert.False(approvedExtra.CanGuestEditName);
            Assert.False(approvedExtra.CanGuestRemove);

            // Mode 2X: Default = 0, AllowRequests = false -> party B (Override=null) blocked, VIP party C (Override=2) allowed up to 2 then blocked!
            var mode1Settings = await Read<RsvpSettingsDto>(await owner.PutAsJsonAsync(route + "/rsvp-settings",
                new SaveRsvpSettings(withOverrides.Version, DefaultAdditionalGuestLimit: 0, AllowAdditionalGuestRequests: false)));
            Assert.Equal((0, false), (mode1Settings.DefaultAdditionalGuestLimit, mode1Settings.AllowAdditionalGuestRequests));

            var pathB = $"/api/rsvp/{invB.InvitationToken}/receptions/{invB.Id}";
            var blockedB = await guestClient.PostAsJsonAsync(pathB, new SubmitRsvp(0, "ATTENDING", Attendees: [
                new(hostGuestB.Id, null, "ATTENDING", hostGuestB.Id),
                new(null, "Người Lạ", "ATTENDING")
            ]));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, blockedB.StatusCode);
            Assert.Contains("RSVP_EXTRA_PEOPLE", await blockedB.Content.ReadAsStringAsync());

            // VIP party C with Override = 2 under Mode 1 (Rule 1A): self-adds 2, blocked on 3rd
            var partyC = await CreateGuest(owner, planning, new CreatePlanningGuest("Sếp C", AdditionalGuestLimitOverride: 2));
            var invC = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Include(x => x.Members).AsNoTracking().SingleAsync(i => i.Id == partyC.Id);
            var hostGuestC = Assert.Single(invC.Members);
            var pathC = $"/api/rsvp/{invC.InvitationToken}/receptions/{invC.Id}";
            var c1 = await Read<RsvpDto>(await guestClient.PostAsJsonAsync(pathC, new SubmitRsvp(0, "ATTENDING", Attendees: [
                new(hostGuestC.Id, null, "ATTENDING", hostGuestC.Id),
                new(null, "VIP +1", "ATTENDING"),
                new(null, "VIP +2", "ATTENDING")
            ])));
            Assert.Equal((3, 2, 0), (c1.PartySize, c1.UsedAdditionalGuestCount, c1.RemainingAdditionalGuestCount));
            var cBlocked = await guestClient.PutAsJsonAsync(pathC, new SubmitRsvp(c1.Version, "ATTENDING", Attendees: [
                new(hostGuestC.Id, null, "ATTENDING", hostGuestC.Id),
                new(c1.Participants[1].Id, null, "ATTENDING", c1.Participants[1].Id),
                new(c1.Participants[2].Id, null, "ATTENDING", c1.Participants[2].Id),
                new(null, "VIP +3", "ATTENDING")
            ]));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, cBlocked.StatusCode);
            Assert.Contains("RSVP_EXTRA_PEOPLE", await cBlocked.Content.ReadAsStringAsync());
        });

    [PostgreSqlFact]
    public Task GuestCanRenameAndRemovePlusOneWithSeatGiftCheckInGuardsAndDashboardOriginStats() =>
        SchemaV2MigrationTests.InDatabase(async db =>
        {
            await db.Database.MigrateAsync();
            await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!,
                additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
            using var owner = await CoHostPermissionTests.SignIn(factory, "plan-d-3a");
            var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "plan-d-3a");
            var reception = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions",
                new CreateReception("Tiệc 3A", MaxCapacity: 100)));
            var route = $"/api/weddings/{wedding.Id}/receptions/{reception.Id}";
            var planning = route + "/guest-planning";

            // Family of 3 HOST_INVITED + Override 1
            var family = await CreateGuest(owner, planning, new CreatePlanningGuest("Anh An",
                Companions: ["Chị Bình", "Bé Minh"], AdditionalGuestLimitOverride: 1));
            var inv = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Include(x => x.Members).AsNoTracking().SingleAsync(i => i.Id == family.Id);
            var hostMembers = inv.Members.OrderBy(m => m.InvitationOrder).ToList();

            await ReceptionRsvpFixture.Open(owner, wedding.Id, reception.Id);
            using var guestClient = factory.CreateHttpsClient();
            var path = $"/api/rsvp/{inv.InvitationToken}/receptions/{inv.Id}";

            // Add 1 GUEST_PLUS_ONE ("Lân")
            var r1 = await Read<RsvpDto>(await guestClient.PostAsJsonAsync(path, new SubmitRsvp(0, "ATTENDING", Attendees: [
                new(hostMembers[0].Id, null, "ATTENDING", hostMembers[0].Id),
                new(hostMembers[1].Id, null, "ATTENDING", hostMembers[1].Id),
                new(hostMembers[2].Id, null, "ATTENDING", hostMembers[2].Id),
                new(null, "Lân", "ATTENDING")
            ])));
            var plusOne = Assert.Single(r1.Participants, p => p.Origin == GuestOrigin.GuestPlusOne);
            Assert.Equal("Lân", plusOne.FullName);

            // Seat plusOne on a table -> rename in-place must preserve Guest.Id & SeatAssignment!
            var table = new SeatingTable { Id = Guid.NewGuid(), WeddingId = wedding.Id, Name = "Bàn 1", Capacity = 10 };
            db.Add(table);
            db.Entry(table).Property("ReceptionId").CurrentValue = reception.Id;
            db.Add(new SeatAssignment { TableId = table.Id, GuestId = plusOne.Id, SeatNumber = 1 });
            await db.SaveChangesAsync();

            // Rename "Lân" -> "Lan" and try renaming host member "Anh An" -> "Hacker" (must stay "Anh An")
            var r2 = await Read<RsvpDto>(await guestClient.PutAsJsonAsync(path, new SubmitRsvp(r1.Version, "ATTENDING", Attendees: [
                new(hostMembers[0].Id, "Hacker", "ATTENDING", hostMembers[0].Id),
                new(hostMembers[1].Id, null, "ATTENDING", hostMembers[1].Id),
                new(hostMembers[2].Id, null, "ATTENDING", hostMembers[2].Id),
                new(plusOne.Id, "Lan", "ATTENDING", plusOne.Id)
            ])));
            Assert.Equal("Anh An", r2.Participants.Single(p => p.Id == hostMembers[0].Id).FullName);
            Assert.Equal("Lan", r2.Participants.Single(p => p.Id == plusOne.Id).FullName);
            Assert.True(await db.Set<SeatAssignment>().AnyAsync(s => s.GuestId == plusOne.Id && s.TableId == table.Id));

            // Dashboard BUG-05 verification: 3 HOST_INVITED + 1 GUEST_PLUS_ONE = 4 Expected, ONLY 1 Companion (not 3!)
            var dash = await Read<RsvpDashboardDto>(await owner.GetAsync(route + "/rsvps/dashboard"));
            Assert.Equal((4, 1, 1, 3, 1, 0), (dash.People.Expected, dash.People.Companions, dash.People.ConfirmedInvitations,
                dash.People.HostInvitedConfirmed, dash.People.GuestPlusOneConfirmed, dash.People.HostApprovedExtraConfirmed));

            // Cannot remove HOST_INVITED from guest form
            var removeHost = await guestClient.PutAsJsonAsync(path, new SubmitRsvp(r2.Version, "ATTENDING",
                Attendees: [new(hostMembers[0].Id, null, "ATTENDING", hostMembers[0].Id)],
                RemoveGuestIds: [hostMembers[1].Id]));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, removeHost.StatusCode);
            Assert.Contains("RSVP_REMOVE_FORBIDDEN", await removeHost.Content.ReadAsStringAsync());

            // Remove GUEST_PLUS_ONE ("Lan") -> frees slot & unseats!
            var r3 = await Read<RsvpDto>(await guestClient.PutAsJsonAsync(path, new SubmitRsvp(r2.Version, "ATTENDING",
                Attendees: [
                    new(hostMembers[0].Id, null, "ATTENDING", hostMembers[0].Id),
                    new(hostMembers[1].Id, null, "ATTENDING", hostMembers[1].Id),
                    new(hostMembers[2].Id, null, "ATTENDING", hostMembers[2].Id)
                ],
                RemoveGuestIds: [plusOne.Id])));
            Assert.Equal((3, 0, 1), (r3.PartySize, r3.UsedAdditionalGuestCount, r3.RemainingAdditionalGuestCount));
            Assert.False(await db.Set<SeatAssignment>().AnyAsync(s => s.GuestId == plusOne.Id));

            // Add replacement +1 ("Hùng") with restored slot, link a Gift -> guest remove must be blocked!
            var r4 = await Read<RsvpDto>(await guestClient.PutAsJsonAsync(path, new SubmitRsvp(r3.Version, "ATTENDING", Attendees: [
                new(hostMembers[0].Id, null, "ATTENDING", hostMembers[0].Id),
                new(hostMembers[1].Id, null, "ATTENDING", hostMembers[1].Id),
                new(hostMembers[2].Id, null, "ATTENDING", hostMembers[2].Id),
                new(null, "Hùng", "ATTENDING")
            ])));
            var hung = Assert.Single(r4.Participants, p => p.FullName == "Hùng");
            using var giftReq = new HttpRequestMessage(HttpMethod.Post, route + "/gifts")
            { Content = JsonContent.Create(new RecordGift(Gift.Cash, ReceptionInvitationId: inv.Id, GiverGuestId: hung.Id, FromDesk: true)) };
            giftReq.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            Assert.True((await owner.SendAsync(giftReq)).IsSuccessStatusCode);

            var r4State = await Read<RsvpDto>(await guestClient.GetAsync($"/api/rsvp/{inv.InvitationToken}"));
            var hungState = Assert.Single(r4State.Participants, p => p.Id == hung.Id);
            Assert.False(hungState.CanGuestRemove);
            Assert.Equal("HAS_GIFT", hungState.GuestRemoveBlockedReason);

            var blockedGiftRemove = await guestClient.PutAsJsonAsync(path, new SubmitRsvp(r4.Version, "ATTENDING",
                Attendees: [
                    new(hostMembers[0].Id, null, "ATTENDING", hostMembers[0].Id),
                    new(hostMembers[1].Id, null, "ATTENDING", hostMembers[1].Id),
                    new(hostMembers[2].Id, null, "ATTENDING", hostMembers[2].Id)
                ],
                RemoveGuestIds: [hung.Id]));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, blockedGiftRemove.StatusCode);
            Assert.Contains("RSVP_GUEST_HAS_GIFT", await blockedGiftRemove.Content.ReadAsStringAsync());

            // Also verify HOST_APPROVED_EXTRA cannot be removed to mint a free slot
            var extraReqResp = await guestClient.PutAsJsonAsync(path, new SubmitRsvp(r4.Version, "ATTENDING", Attendees: [
                new(hostMembers[0].Id, null, "ATTENDING", hostMembers[0].Id),
                new(hostMembers[1].Id, null, "ATTENDING", hostMembers[1].Id),
                new(hostMembers[2].Id, null, "ATTENDING", hostMembers[2].Id),
                new(hung.Id, null, "ATTENDING", hung.Id),
                new(null, "Duyệt Thêm", "ATTENDING")
            ]));
            var extraQueued = (await extraReqResp.Content.ReadFromJsonAsync<RsvpDto>())!;
            var extraApproved = await Read<RsvpDto>(await owner.PostAsync(route + $"/rsvps/requests/{extraQueued.PendingRequest!.Id}/approve", null));
            var approvedPerson = Assert.Single(extraApproved.Participants, p => p.FullName == "Duyệt Thêm");
            var blockedApprovedRemove = await guestClient.PutAsJsonAsync(path, new SubmitRsvp(extraApproved.Version, "ATTENDING",
                Attendees: [
                    new(hostMembers[0].Id, null, "ATTENDING", hostMembers[0].Id),
                    new(hostMembers[1].Id, null, "ATTENDING", hostMembers[1].Id),
                    new(hostMembers[2].Id, null, "ATTENDING", hostMembers[2].Id),
                    new(hung.Id, null, "ATTENDING", hung.Id)
                ],
                RemoveGuestIds: [approvedPerson.Id]));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, blockedApprovedRemove.StatusCode);
            Assert.Contains("RSVP_REMOVE_FORBIDDEN", await blockedApprovedRemove.Content.ReadAsStringAsync());
        });

    [PostgreSqlFact]
    public Task HostRemovingLastHostInvitedWhenPlusOnesRemainRequiresPromoteOrArchiveChoice() =>
        SchemaV2MigrationTests.InDatabase(async db =>
        {
            await db.Database.MigrateAsync();
            await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!,
                additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
            using var owner = await CoHostPermissionTests.SignIn(factory, "plan-d-last-host");
            var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "plan-d-last-host");
            var reception = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions",
                new CreateReception("Tiệc Last Host", MaxCapacity: 100)));
            var route = $"/api/weddings/{wedding.Id}/receptions/{reception.Id}";
            var planning = route + "/guest-planning";

            // Case 1: PROMOTE
            var p1 = await CreateGuest(owner, planning, new CreatePlanningGuest("Gốc 1", AdditionalGuestLimitOverride: 1));
            var p2 = await CreateGuest(owner, planning, new CreatePlanningGuest("Gốc 2", AdditionalGuestLimitOverride: 1));
            await ReceptionRsvpFixture.Open(owner, wedding.Id, reception.Id);
            using var guestClient = factory.CreateHttpsClient();

            async Task<(ReceptionInvitation Inv, Guest HostGuest, Guest PlusOne)> AddPlusOne(Guid invId, string plusName)
            {
                var inv = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Include(x => x.Members).AsNoTracking().SingleAsync(i => i.Id == invId);
                var hg = Assert.Single(inv.Members);
                var r = await Read<RsvpDto>(await guestClient.PostAsJsonAsync($"/api/rsvp/{inv.InvitationToken}/receptions/{inv.Id}",
                    new SubmitRsvp(0, "ATTENDING", Attendees: [new(hg.Id, null, "ATTENDING", hg.Id), new(null, plusName, "ATTENDING")])));
                var plusOneId = r.Participants.Single(x => x.FullName == plusName).Id;
                var po = await db.Set<Guest>().AsNoTracking().SingleAsync(g => g.Id == plusOneId);
                var refreshed = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking().SingleAsync(i => i.Id == invId);
                return (refreshed, hg, po);
            }

            var (inv1, hg1, po1) = await AddPlusOne(p1.Id, "Đi Cùng 1");
            // Omitting remainingPlusOneAction -> 422 LAST_HOST_INVITED_HAS_PLUS_ONES
            var missingChoice = await owner.DeleteAsync($"{planning}/wedding-guests/{inv1.Id}/members/{hg1.Id}?expectedVersion={inv1.Version}");
            Assert.Equal(HttpStatusCode.UnprocessableEntity, missingChoice.StatusCode);
            Assert.Contains("LAST_HOST_INVITED_HAS_PLUS_ONES", await missingChoice.Content.ReadAsStringAsync());

            // PROMOTE -> po1 becomes HOST_INVITED, hg1 archived
            var promote = await owner.DeleteAsync($"{planning}/wedding-guests/{inv1.Id}/members/{hg1.Id}?expectedVersion={inv1.Version}&remainingPlusOneAction=PROMOTE");
            Assert.Equal(HttpStatusCode.NoContent, promote.StatusCode);
            Assert.Equal(GuestOrigin.HostInvited, (await db.Set<Guest>().AsNoTracking().SingleAsync(g => g.Id == po1.Id)).Origin);
            Assert.NotNull((await db.Set<Guest>().IgnoreQueryFilters().AsNoTracking().SingleAsync(g => g.Id == hg1.Id)).ArchivedAt);

            // Case 2: ARCHIVE_INVITATION -> archives whole invitation & clears token, preserves RSVP history
            var (inv2, hg2, po2) = await AddPlusOne(p2.Id, "Đi Cùng 2");
            var archive = await owner.DeleteAsync($"{planning}/wedding-guests/{inv2.Id}/members/{hg2.Id}?expectedVersion={inv2.Version}&remainingPlusOneAction=ARCHIVE_INVITATION");
            Assert.Equal(HttpStatusCode.NoContent, archive.StatusCode);
            var archivedInv = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking().SingleAsync(i => i.Id == inv2.Id);
            Assert.NotNull(archivedInv.ArchivedAt);
            Assert.Null(archivedInv.InvitationToken);
            Assert.NotNull((await db.Set<Guest>().IgnoreQueryFilters().AsNoTracking().SingleAsync(g => g.Id == po2.Id)).ArchivedAt);
            Assert.True(await db.Set<InviteMe.Domain.Rsvps.RsvpResponse>().IgnoreQueryFilters().AnyAsync(r => r.ReceptionInvitationId == inv2.Id));
        });

    private static async Task<PlanningGuestDto> CreateGuest(HttpClient owner, string planning, CreatePlanningGuest input)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, planning + "/guests") { Content = JsonContent.Create(input) };
        req.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return await Read<PlanningGuestDto>(await owner.SendAsync(req));
    }

    private static async Task<T> Read<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }
}
