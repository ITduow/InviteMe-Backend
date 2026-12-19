using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InviteMe.Application.Common.Models;
using InviteMe.Application.Features.Billing;
using InviteMe.Application.Features.Gifts;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Weddings.CoHosts;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Domain.CheckIn;
using InviteMe.Domain.Gifts;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Invitations;
using InviteMe.Domain.Seating;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.IntegrationTests;

/// <summary>
/// Sprint 0 (S0.3 &amp; S7.2): Freezes origin/main RSVP behavior (2-step roster + member decisions,
/// invited 2 -> submit 4 and invited 1 -> submit 6 queuing EXTRA_PEOPLE without AUTO_SMALL_PARTY,
/// capacity/quota checks on approve, phase rules, saved-name protection) and captures a redacted
/// pre-migration legacy data manifest for Sprint 3 &amp; Sprint 9 reconciliation.
/// </summary>
[Trait("Category", "PostgreSQL")]
public sealed class APlusBaselineCharacterizationTests
{
    private static readonly JsonSerializerOptions PrettyJson = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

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

            var invited2 = await CreateGuestAsync(owner, recGuestPath, new CreatePlanningGuest("Nguyễn Văn Minh", ExpectedPeople: 2, Phone: "0901111222"));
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

            // 3. Step 1 (Roster): create 3 companions on invited2 (total 4 people with leader)
            var hubPath2 = $"/api/rsvp/{tokens[invited2.Id]}";
            var createdMembers2 = await ReadAsync<List<CreatedRsvpMemberDto>>(
                await guestClient.PostAsJsonAsync(
                    hubPath2 + "/members/batch",
                    new CreateRsvpMembers([
                        new(Guid.NewGuid(), "Trần Thị Lan"),
                        new(Guid.NewGuid(), "Nguyễn Bé An"),
                        new(Guid.NewGuid(), "Nguyễn Bé Bình")
                    ])));
            Assert.Equal(3, createdMembers2.Count);

            var hub2 = await ReadAsync<RsvpHubDto>(await guestClient.GetAsync(hubPath2 + "/hub"));
            Assert.Single(hub2.Receptions);
            Assert.Equal(3, hub2.KnownCompanions.Count);

            // 4. Step 2: Invited 2 -> Submit 4 ATTENDING while OPEN => 2 confirmed immediately, +2 queued as EXTRA_PEOPLE
            var submit4Attendees = new List<RsvpAttendee>
            {
                new(null, "Attempted Rename Ignored", "ATTENDING", hub2.LeaderGuestId)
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
            Assert.Equal("Nguyễn Văn Minh", submit4Dto.Participants.First(p => p.GuestId == hub2.LeaderGuestId).FullName);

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
            var submit6Attendees = new List<RsvpAttendee> { new(null, null, "ATTENDING", hub1.LeaderGuestId) };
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

    [PostgreSqlFact]
    public Task LegacyMultiReceptionFixture_ProducesDeterministicRedactedManifest() =>
        SchemaV2MigrationTests.InDatabase(async db =>
        {
            await db.Database.MigrateAsync();
            await using var factory = new DatabaseApiFactory(
                db.Database.GetConnectionString()!,
                additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });

            using var owner = await CoHostPermissionTests.SignIn(factory, "s0-legacy-manifest-owner");
            var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "s0-legacy-manifest");
            await PlanApiTests.UseBasicPlan(db, wedding.Id);
            await PlanApiTests.SetReceptionLimit(db, InviteMe.Domain.Billing.Plan.Basic, 3);
            var basePath = $"/api/weddings/{wedding.Id}";

            var recA = await CreateReceptionForBaselineAsync(owner, wedding.Id, "BRIDE", "Tiệc ở quê", maxCapacity: 250);
            var recB = await CreateReceptionForBaselineAsync(owner, wedding.Id, "GROOM", "Tiệc bạn bè", maxCapacity: 300);

            var now = DateTimeOffset.UtcNow;
            foreach (var r in new[] { recA, recB })
            {
                var cur = (await owner.GetFromJsonAsync<ReceptionDto>($"{basePath}/receptions/{r.Id}"))!;
                await EnsureStatusAsync(
                    await owner.PutAsJsonAsync(
                        $"{basePath}/receptions/{r.Id}/rsvp-window",
                        new SetReceptionRsvp(cur.Version, now.AddHours(-2), now.AddDays(10), false)),
                    HttpStatusCode.OK);
            }

            // Shared legacy Party across A & B (only exists in legacy pre-A+ data)
            var invA = await CreateGuestAsync(
                owner,
                $"{basePath}/receptions/{recA.Id}/guest-planning",
                new CreatePlanningGuest("Nguyễn Văn Minh", ExpectedPeople: 2, Phone: "0905555666", Email: "minh.qa@example.test"));

            var invAEntity = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.Id == invA.Id);
            var sharedParty = await db.Set<Party>().SingleAsync(p => p.Id == invAEntity.PartyId);

            // Direct DB seed of second ReceptionInvitation on the same legacy Party + shared/A-only/B-only/unallocated members
            // so this fixture remains reproducible even after A+ removes cross-reception Party allocation endpoints.
            var lan = new Guest { Id = Guid.NewGuid(), WeddingId = wedding.Id, PartyId = sharedParty.Id, FullName = "Trần Thị Lan" };
            var hung = new Guest { Id = Guid.NewGuid(), WeddingId = wedding.Id, PartyId = sharedParty.Id, FullName = "Lê Văn Hùng" };
            var unallocated = new Guest { Id = Guid.NewGuid(), WeddingId = wedding.Id, PartyId = sharedParty.Id, FullName = "Người Chưa Phân Bổ" };
            db.AddRange(lan, hung, unallocated);

            var slotA2 = await db.Set<InvitationSlot>().IgnoreQueryFilters()
                .SingleAsync(s => s.InvitationId == invA.Id && s.Position == 2);
            slotA2.GuestId = lan.Id;
            slotA2.Register();
            slotA2.AttendanceStatus = "ATTENDING";
            var slotA1 = await db.Set<InvitationSlot>().IgnoreQueryFilters()
                .SingleAsync(s => s.InvitationId == invA.Id && s.Position == 1);
            slotA1.AttendanceStatus = "ATTENDING";

            var rawTokenB = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            var invB = new ReceptionInvitation
            {
                Id = Guid.NewGuid(),
                WeddingId = wedding.Id,
                PartyId = sharedParty.Id,
                Party = sharedParty,
                InvitationToken = rawTokenB,
                GiftTransferCode = "MCLEGACYB2",
                Version = 1
            };
            db.Add(invB);
            db.Entry(invB).Property("ReceptionId").CurrentValue = recB.Id;
            var slotB1 = new InvitationSlot
            {
                Id = Guid.NewGuid(),
                WeddingId = wedding.Id,
                PartyId = sharedParty.Id,
                InvitationId = invB.Id,
                ReceptionId = recB.Id,
                Position = 1,
                Role = "PRIMARY",
                GuestId = sharedParty.LeaderGuestId,
                AttendanceStatus = "ATTENDING"
            };
            slotB1.ParticipantId = slotB1.Id;
            var slotB2 = new InvitationSlot
            {
                Id = Guid.NewGuid(),
                WeddingId = wedding.Id,
                PartyId = sharedParty.Id,
                InvitationId = invB.Id,
                ReceptionId = recB.Id,
                Position = 2,
                Role = "COMPANION",
                GuestId = hung.Id,
                AttendanceStatus = "PENDING"
            };
            slotB2.ParticipantId = slotB2.Id;
            db.AddRange(slotB1, slotB2);

            // Legacy null-scope invitation + revoked token + seating + check-in + gift
            var nullScopeToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            var legacyNullParty = new Party
            {
                Id = Guid.NewGuid(),
                WeddingId = wedding.Id,
                RecipientName = "Khách Legacy Chưa Gán Tiệc",
                Side = "UNSPECIFIED",
                Group = GuestGroupKind.OTHER,
                InvitationToken = null
            };
            var legacyNullInv = new ReceptionInvitation
            {
                Id = Guid.NewGuid(),
                WeddingId = wedding.Id,
                PartyId = legacyNullParty.Id,
                Party = legacyNullParty,
                InvitationToken = nullScopeToken,
                ExpectedPeople = 1,
                Version = 1
            };
            db.Add(legacyNullInv);

            var revokedRaw = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            var revokedDigest = RevokedInvitationToken.Digest(revokedRaw);
            db.Add(new RevokedInvitationToken
            {
                TokenDigest = revokedDigest,
                SourceReceptionId = recA.Id,
                RevokedAt = now
            });

            var tableA = new SeatingTable { Id = Guid.NewGuid(), WeddingId = wedding.Id, Name = "Bàn 01", Capacity = 10 };
            db.Add(tableA);
            db.Entry(tableA).Property("ReceptionId").CurrentValue = recA.Id;
            db.Add(new SeatAssignment { PlaceId = slotA1.Id, TableId = tableA.Id, SeatNumber = 1 });

            var checkInA = new GuestCheckIn
            {
                Id = Guid.NewGuid(),
                WeddingId = wedding.Id,
                GuestId = invA.Id,
                PlaceId = slotA1.Id,
                ParticipantId = slotA1.Id,
                CheckedInAt = now,
                CheckedInBy = wedding.OwnerUserId,
                Kind = "INVITED"
            };
            db.Add(checkInA);
            db.Entry(checkInA).Property("ReceptionId").CurrentValue = recA.Id;

            var giftA = Gift.Recorded(wedding.Id, invA.Id, "Nguyễn Văn Minh", Gift.Cash, 1_000_000, "Mừng Lễ Vu Quy", wedding.OwnerUserId, now, now)
                .RecordedAtReception(recA.Id);
            db.Add(giftA);

            await db.SaveChangesAsync();

            var activeSlotsCount = await db.Set<InvitationSlot>().IgnoreQueryFilters()
                .CountAsync(s => s.WeddingId == wedding.Id && s.ArchivedAt == null);
            var giftSum = await db.Set<Gift>().IgnoreQueryFilters()
                .Where(g => g.WeddingId == wedding.Id)
                .SumAsync(g => g.AmountReceived ?? 0);

            Assert.Equal(5, activeSlotsCount);
            Assert.Equal(1_000_000m, giftSum);

            var manifestPath = Environment.GetEnvironmentVariable("INVITEME_S0_MANIFEST_PATH");
            if (!string.IsNullOrWhiteSpace(manifestPath))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(manifestPath)!);
                var manifest = new
                {
                    capturedAtUtc = DateTimeOffset.UtcNow,
                    weddingId = wedding.Id,
                    receptions = new[] { new { recA.Id, name = "Tiệc ở quê" }, new { recB.Id, name = "Tiệc bạn bè" } },
                    counts = new
                    {
                        parties = await db.Set<Party>().CountAsync(p => p.WeddingId == wedding.Id),
                        guests = await db.Set<Guest>().CountAsync(g => g.WeddingId == wedding.Id),
                        invitations = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().CountAsync(i => i.WeddingId == wedding.Id),
                        nullScopeInvitations = await db.Set<ReceptionInvitation>().IgnoreQueryFilters()
                            .CountAsync(i => i.WeddingId == wedding.Id && EF.Property<Guid?>(i, "ReceptionId") == null),
                        activeSlots = activeSlotsCount,
                        seatAssignments = await db.Set<SeatAssignment>().CountAsync(a => a.TableId == tableA.Id),
                        checkIns = await db.Set<GuestCheckIn>().IgnoreQueryFilters().CountAsync(c => c.WeddingId == wedding.Id),
                        gifts = await db.Set<Gift>().IgnoreQueryFilters().CountAsync(g => g.WeddingId == wedding.Id),
                        giftTotalVnd = giftSum,
                        revokedTokens = await db.Set<RevokedInvitationToken>().CountAsync(t => t.TokenDigest == revokedDigest)
                    },
                    tokenSha256Digests = new
                    {
                        sharedPartyTokenHash = HashToken(sharedParty.InvitationToken),
                        invATokenHash = HashToken(invAEntity.InvitationToken),
                        invBTokenHash = HashToken(rawTokenB),
                        nullScopeTokenHash = HashToken(nullScopeToken),
                        revokedTokenHash = RevokedInvitationToken.Digest(revokedRaw)
                    }
                };
                await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(manifest, PrettyJson));
            }
        });

    private static string? HashToken(string? raw) =>
        string.IsNullOrEmpty(raw)
            ? null
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));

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
