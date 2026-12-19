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
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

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
            await db.GetService<IMigrator>()
                .MigrateAsync("20261219145143_Sprint1_WorkspaceAndNamedReceptions");

            var now = DateTimeOffset.UtcNow;
            var ownerId = Guid.NewGuid();
            var weddingId = Guid.NewGuid();
            var recAId = Guid.NewGuid();
            var recBId = Guid.NewGuid();
            var sharedPartyId = Guid.NewGuid();
            var leaderId = Guid.NewGuid();
            var lanId = Guid.NewGuid();
            var hungId = Guid.NewGuid();
            var unallocatedId = Guid.NewGuid();
            var invAId = Guid.NewGuid();
            var invBId = Guid.NewGuid();
            var slotA1Id = Guid.NewGuid();
            var slotA2Id = Guid.NewGuid();
            var slotB1Id = Guid.NewGuid();
            var slotB2Id = Guid.NewGuid();
            var legacyNullPartyId = Guid.NewGuid();
            var legacyNullLeaderId = Guid.NewGuid();
            var legacyNullInvId = Guid.NewGuid();
            var legacyNullSlotId = Guid.NewGuid();
            var tableAId = Guid.NewGuid();
            var checkInAId = Guid.NewGuid();
            var giftAId = Guid.NewGuid();

            var sharedToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            var rawTokenA = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            var rawTokenB = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            var nullScopeToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            var revokedRaw = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            var revokedDigest = RevokedInvitationToken.Digest(revokedRaw);

            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO inviteme.users (id, email, full_name, status)
                VALUES ({ownerId}, {"s0-legacy-owner@example.test"}, {"Owner S0"}, 'ACTIVE');

                INSERT INTO inviteme.weddings (id, owner_user_id, title, slug, status)
                VALUES ({weddingId}, {ownerId}, {"Minh & Lan"}, {"s0-legacy-" + weddingId.ToString("N")[..8]}, 'DRAFT');

                INSERT INTO inviteme.wedding_settings (wedding_id)
                VALUES ({weddingId});

                INSERT INTO inviteme.wedding_receptions ("Id", "WeddingId", "Name", "InvitationTitle", "IsLegacy", "Status", "Timezone", "MaxCapacity", "Version", "CreatedAt", "UpdatedAt", "RsvpOpensAt", "RsvpDeadline")
                VALUES
                    ({recAId}, {weddingId}, {"Tiệc ở quê"}, {"Lễ Vu Quy"}, FALSE, 'ACTIVE', 'Asia/Ho_Chi_Minh', 250, 1, {now}, {now}, {now.AddHours(-2)}, {now.AddDays(10)}),
                    ({recBId}, {weddingId}, {"Tiệc bạn bè"}, {"Tiệc Báo Hỷ"}, FALSE, 'ACTIVE', 'Asia/Ho_Chi_Minh', 300, 1, {now}, {now}, {now.AddHours(-2)}, {now.AddDays(10)});

                INSERT INTO inviteme.parties ("Id", "WeddingId", "LeaderGuestId", "RecipientName", "Side", "Group", "Phone", "Email", "InvitationToken", "Version", "CreatedAt", "UpdatedAt")
                VALUES
                    ({sharedPartyId}, {weddingId}, {leaderId}, {"Nguyễn Văn Minh"}, 'UNSPECIFIED', 'FRIENDS', '0905555666', 'minh.qa@example.test', {sharedToken}, 1, {now}, {now}),
                    ({legacyNullPartyId}, {weddingId}, {legacyNullLeaderId}, {"Khách Legacy Chưa Gán Tiệc"}, 'UNSPECIFIED', 'OTHER', NULL, NULL, NULL, 1, {now}, {now});

                INSERT INTO inviteme.guests ("Id", "WeddingId", "PartyId", "FullName", "Phone", "Email", "Version")
                VALUES
                    ({leaderId}, {weddingId}, {sharedPartyId}, {"Nguyễn Văn Minh"}, '0905555666', 'minh.qa@example.test', 1),
                    ({lanId}, {weddingId}, {sharedPartyId}, {"Trần Thị Lan"}, NULL, NULL, 1),
                    ({hungId}, {weddingId}, {sharedPartyId}, {"Lê Văn Hùng"}, NULL, NULL, 1),
                    ({unallocatedId}, {weddingId}, {sharedPartyId}, {"Người Chưa Phân Bổ"}, NULL, NULL, 1),
                    ({legacyNullLeaderId}, {weddingId}, {legacyNullPartyId}, {"Khách Legacy Chưa Gán Tiệc"}, NULL, NULL, 1);

                INSERT INTO inviteme.reception_invitations ("Id", "WeddingId", "WeddingGuestId", "InvitationToken", "GiftTransferCode", "Version", reception_id)
                VALUES
                    ({invAId}, {weddingId}, {sharedPartyId}, {rawTokenA}, 'MCLEGACYA1', 1, {recAId}),
                    ({invBId}, {weddingId}, {sharedPartyId}, {rawTokenB}, 'MCLEGACYB2', 1, {recBId}),
                    ({legacyNullInvId}, {weddingId}, {legacyNullPartyId}, {nullScopeToken}, NULL, 1, NULL);

                INSERT INTO inviteme.invitation_slots ("Id", "WeddingId", "PartyId", "ReceptionId", "InvitationId", "PersonGuestId", "Position", "ParticipantId", "DisplayLabel", "Role", "AttendanceStatus")
                VALUES
                    ({slotA1Id}, {weddingId}, {sharedPartyId}, {recAId}, {invAId}, {leaderId}, 1, {slotA1Id}, '', 'PRIMARY', 'ATTENDING'),
                    ({slotA2Id}, {weddingId}, {sharedPartyId}, {recAId}, {invAId}, {lanId}, 2, {slotA2Id}, '', 'COMPANION', 'ATTENDING'),
                    ({slotB1Id}, {weddingId}, {sharedPartyId}, {recBId}, {invBId}, {leaderId}, 1, {slotB1Id}, '', 'PRIMARY', 'ATTENDING'),
                    ({slotB2Id}, {weddingId}, {sharedPartyId}, {recBId}, {invBId}, {hungId}, 2, {slotB2Id}, '', 'COMPANION', 'PENDING'),
                    ({legacyNullSlotId}, {weddingId}, {legacyNullPartyId}, NULL, {legacyNullInvId}, {legacyNullLeaderId}, 1, {legacyNullSlotId}, '', 'PRIMARY', 'PENDING');

                INSERT INTO inviteme.revoked_invitation_tokens ("TokenDigest", "SourceReceptionId", "RevokedAt")
                VALUES ({revokedDigest}, {recAId}, {now});

                INSERT INTO inviteme.seating_tables ("Id", "WeddingId", "Name", "Capacity", reception_id)
                VALUES ({tableAId}, {weddingId}, 'Bàn 01', 10, {recAId});

                INSERT INTO inviteme.seat_assignments ("PlaceId", "TableId", "SeatNumber")
                VALUES ({slotA1Id}, {tableAId}, 1);

                INSERT INTO inviteme.guest_check_ins ("Id", "WeddingId", "GuestId", "PlaceId", "ParticipantId", "CheckedInAt", "CheckedInBy", "Kind", reception_id)
                VALUES ({checkInAId}, {weddingId}, {invAId}, {slotA1Id}, {slotA1Id}, {now}, {ownerId}, 'INVITED', {recAId});

                INSERT INTO inviteme.gifts (id, wedding_id, guest_id, giver_name, method, amount_received, message, message_public, status, confirmation, recorded_by, created_at, expires_at, paid_at, reception_id)
                VALUES ({giftAId}, {weddingId}, {invAId}, 'Nguyễn Văn Minh', 'CASH', 1000000, 'Mừng Lễ Vu Quy', FALSE, 'PAID', 'MANUAL', {ownerId}, {now}, {now.AddDays(30)}, {now}, {recAId});
                """);

            await db.Database.MigrateAsync();

            var activeSlotsCount = await db.Set<InvitationSlot>().IgnoreQueryFilters()
                .CountAsync(s => s.WeddingId == weddingId && s.ArchivedAt == null);
            var giftSum = await db.Set<Gift>().IgnoreQueryFilters()
                .Where(g => g.WeddingId == weddingId)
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
                    weddingId,
                    receptions = new[] { new { Id = recAId, name = "Tiệc ở quê" }, new { Id = recBId, name = "Tiệc bạn bè" } },
                    counts = new
                    {
                        parties = await db.Set<Party>().CountAsync(p => p.WeddingId == weddingId),
                        guests = await db.Set<Guest>().CountAsync(g => g.WeddingId == weddingId),
                        invitations = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().CountAsync(i => i.WeddingId == weddingId),
                        nullScopeInvitations = await db.Set<ReceptionInvitation>().IgnoreQueryFilters()
                            .CountAsync(i => i.WeddingId == weddingId && EF.Property<Guid?>(i, "ReceptionId") == null),
                        activeSlots = activeSlotsCount,
                        seatAssignments = await db.Set<SeatAssignment>().CountAsync(a => a.TableId == tableAId),
                        checkIns = await db.Set<GuestCheckIn>().IgnoreQueryFilters().CountAsync(c => c.WeddingId == weddingId),
                        gifts = await db.Set<Gift>().IgnoreQueryFilters().CountAsync(g => g.WeddingId == weddingId),
                        giftTotalVnd = giftSum,
                        revokedTokens = await db.Set<RevokedInvitationToken>().CountAsync(t => t.TokenDigest == revokedDigest)
                    },
                    tokenSha256Digests = new
                    {
                        sharedPartyTokenHash = HashToken(sharedToken),
                        invATokenHash = HashToken(rawTokenA),
                        invBTokenHash = HashToken(rawTokenB),
                        nullScopeTokenHash = HashToken(nullScopeToken),
                        revokedTokenHash = revokedDigest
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
