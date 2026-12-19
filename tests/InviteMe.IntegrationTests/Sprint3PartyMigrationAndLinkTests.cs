using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InviteMe.Application.Features.Billing;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Domain.Billing;
using InviteMe.Domain.CheckIn;
using InviteMe.Domain.Gifts;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Invitations;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.Seating;
using InviteMe.Domain.Weddings;
using InviteMe.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace InviteMe.IntegrationTests;

/// <summary>
/// Sprint 3 (S3.1, S3.2, S3.3): Verifies per-reception Party separation, lossless upgrade from origin/main,
/// before/after operational reconciliation, legacy shared multi-reception link compatibility, pending request
/// approval after migration, single-reception A+ token isolation, and DB-level cross-reception write rejection.
/// </summary>
[Trait("Category", "PostgreSQL")]
public sealed class Sprint3PartyMigrationAndLinkTests
{
    private const string OriginMainFinalMigration = "20261210230002_AddArrivalMemberNames";
    private static readonly JsonSerializerOptions JsonWeb = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    [PostgreSqlFact]
    public Task S3_1_And_S3_2_UpgradeFromOriginMain_ReconcilesAllTotals_PreservesLegacyLinks_AndIsolatesNewTokens() =>
        SchemaV2MigrationTests.InDatabase(async db =>
        {
            // 1. Start at exact origin/main final migration (pre-Sprint-1 & pre-Sprint-3)
            await db.GetService<IMigrator>().MigrateAsync(OriginMainFinalMigration);

            var now = DateTimeOffset.UtcNow;
            var ownerId = Guid.NewGuid();
            var weddingId = Guid.NewGuid();
            var recAId = Guid.NewGuid();
            var recBId = Guid.NewGuid();

            // Single-reception party in A
            var singlePartyId = Guid.NewGuid();
            var singleLeaderId = Guid.NewGuid();
            var singleCompanionId = Guid.NewGuid();
            var singleInvId = Guid.NewGuid();
            var singleSlot1Id = Guid.NewGuid();
            var singleSlot2Id = Guid.NewGuid();
            var singleRsvpId = Guid.NewGuid();
            var singleToken = NewHexToken();

            // Shared multi-reception party across A & B
            var sharedPartyId = Guid.NewGuid();
            var sharedLeaderId = Guid.NewGuid(); // Minh (shared in A & B)
            var lanId = Guid.NewGuid();          // Lan (A-only)
            var hungId = Guid.NewGuid();         // Hung (B-only)
            var unallocatedId = Guid.NewGuid();  // Unallocated member (neither A nor B)
            var sharedPartyToken = NewHexToken();
            var invAId = Guid.NewGuid();
            var invBId = Guid.NewGuid();
            var invAToken = NewHexToken();
            var slotA1Id = Guid.NewGuid();
            var slotA2Id = Guid.NewGuid();
            var slotB1Id = Guid.NewGuid();
            var slotB2Id = Guid.NewGuid();
            var rsvpAId = Guid.NewGuid();
            var rsvpBId = Guid.NewGuid();
            var pendingReqBId = Guid.NewGuid();
            var extraBCompanionId = Guid.NewGuid(); // Companion referenced in pending EXTRA_PEOPLE payload on B

            // Archived party + Null-scope party + Uninvited party + Revoked token
            var archivedPartyId = Guid.NewGuid();
            var archivedLeaderId = Guid.NewGuid();
            var archivedInvId = Guid.NewGuid();
            var archivedSlotId = Guid.NewGuid();
            var nullScopePartyId = Guid.NewGuid();
            var nullScopeLeaderId = Guid.NewGuid();
            var nullScopeInvId = Guid.NewGuid();
            var nullScopeSlotId = Guid.NewGuid();
            var nullScopeToken = NewHexToken();
            var uninvitedPartyId = Guid.NewGuid();
            var uninvitedLeaderId = Guid.NewGuid();
            var revokedRaw = NewHexToken();
            var revokedDigest = RevokedInvitationToken.Digest(revokedRaw);

            // Seating, check-in, gifts, send batch/jobs
            var tableAId = Guid.NewGuid();
            var checkInSingleId = Guid.NewGuid();
            var checkInSharedAId = Guid.NewGuid();
            var giftSingleId = Guid.NewGuid();
            var giftSharedAId = Guid.NewGuid();
            var giftSharedBId = Guid.NewGuid();
            var sendBatchAId = Guid.NewGuid();
            var sendJobSingleId = Guid.NewGuid();
            var sendJobSharedAId = Guid.NewGuid();

            var pendingPayloadB = JsonSerializer.Serialize(new SubmitRsvp(
                1,
                "ATTENDING",
                3,
                Note: "Xin thêm 1 chỗ cho tiệc B",
                Attendees:
                [
                    new RsvpAttendee(slotB1Id, null, "ATTENDING", sharedLeaderId),
                    new RsvpAttendee(slotB2Id, null, "ATTENDING", hungId),
                    new RsvpAttendee(null, null, "ATTENDING", extraBCompanionId)
                ]), JsonWeb);

            var responsePayloadB = JsonSerializer.Serialize(new SubmitRsvp(
                0,
                "ATTENDING",
                2,
                Attendees:
                [
                    new RsvpAttendee(slotB1Id, null, "ATTENDING", sharedLeaderId),
                    new RsvpAttendee(slotB2Id, null, "ATTENDING", hungId)
                ]), JsonWeb);

            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO inviteme.users (id, email, full_name, status)
                VALUES ({ownerId}, {"s3-upgrade-owner@example.test"}, {"Chủ Tiệc S3"}, 'ACTIVE');

                INSERT INTO inviteme.weddings (id, owner_user_id, title, slug, status, max_capacity)
                VALUES ({weddingId}, {ownerId}, {"Minh & Lan S3"}, {"minh-lan-s3-" + weddingId.ToString("N")[..6]}, 'PUBLISHED', 500);

                INSERT INTO inviteme.wedding_settings (wedding_id, invitation_design_status, invitation_published_snapshot_json)
                VALUES ({weddingId}, 'PUBLISHED', CAST({"{\"document\":{\"schemaVersion\":1,\"nodes\":[]},\"wording\":[]}"} AS jsonb));

                INSERT INTO inviteme.wedding_receptions ("Id", "WeddingId", "Type", "IsLegacy", "Status", "Timezone", "VenueName", "StartsAt", "EndsAt", "RsvpOpensAt", "RsvpDeadline", "MaxCapacity", "DefaultPartySlots", "Version", "CreatedAt", "UpdatedAt")
                VALUES
                    ({recAId}, {weddingId}, 'BRIDE', FALSE, 'ACTIVE', 'Asia/Ho_Chi_Minh', 'Đà Nẵng Palace', {now.AddDays(15)}, {now.AddDays(15).AddHours(4)}, {now.AddDays(-2)}, {now.AddDays(10)}, 250, 2, 1, {now}, {now}),
                    ({recBId}, {weddingId}, 'GROOM', FALSE, 'ACTIVE', 'Asia/Ho_Chi_Minh', 'White Palace', {now.AddDays(20)}, {now.AddDays(20).AddHours(4)}, {now.AddDays(-2)}, {now.AddDays(12)}, 300, 2, 1, {now}, {now});

                INSERT INTO inviteme.parties ("Id", "WeddingId", "LeaderGuestId", "RecipientName", "Side", "Group", "Phone", "Email", "InvitationToken", "Version", "ArchivedAt", "CreatedAt", "UpdatedAt")
                VALUES
                    ({singlePartyId}, {weddingId}, {singleLeaderId}, 'Phạm Hoàng Nam', 'GROOM', 'COLLEAGUES', '0911000111', 'nam@example.test', NULL, 1, NULL, {now}, {now}),
                    ({sharedPartyId}, {weddingId}, {sharedLeaderId}, 'Nguyễn Văn Minh', 'MUTUAL', 'FRIENDS', '0905555666', 'minh@example.test', {sharedPartyToken}, 2, NULL, {now}, {now}),
                    ({archivedPartyId}, {weddingId}, {archivedLeaderId}, 'Khách Đã Lưu Trữ', 'BRIDE', 'RELATIVES', '0922000222', NULL, NULL, 1, {now.AddDays(-1)}, {now}, {now}),
                    ({nullScopePartyId}, {weddingId}, {nullScopeLeaderId}, 'Khách Legacy Null Scope', 'UNSPECIFIED', 'OTHER', NULL, NULL, NULL, 1, NULL, {now}, {now}),
                    ({uninvitedPartyId}, {weddingId}, {uninvitedLeaderId}, 'Nhóm Chưa Mời Tiệc Nào', 'UNSPECIFIED', 'FRIENDS', '0933000333', NULL, NULL, 1, NULL, {now}, {now});

                INSERT INTO inviteme.guests ("Id", "WeddingId", "PartyId", "FullName", "Phone", "Email", "Version", "ArchivedAt")
                VALUES
                    ({singleLeaderId}, {weddingId}, {singlePartyId}, 'Phạm Hoàng Nam', '0911000111', 'nam@example.test', 1, NULL),
                    ({singleCompanionId}, {weddingId}, {singlePartyId}, 'Vợ Hoàng Nam', NULL, NULL, 1, NULL),
                    ({sharedLeaderId}, {weddingId}, {sharedPartyId}, 'Nguyễn Văn Minh', '0905555666', 'minh@example.test', 1, NULL),
                    ({lanId}, {weddingId}, {sharedPartyId}, 'Trần Thị Lan', NULL, NULL, 1, NULL),
                    ({hungId}, {weddingId}, {sharedPartyId}, 'Lê Văn Hùng', NULL, NULL, 1, NULL),
                    ({extraBCompanionId}, {weddingId}, {sharedPartyId}, 'Bạn Đi Thêm Tiệc B', NULL, NULL, 1, NULL),
                    ({unallocatedId}, {weddingId}, {sharedPartyId}, 'Người Chưa Phân Bổ', NULL, NULL, 1, NULL),
                    ({archivedLeaderId}, {weddingId}, {archivedPartyId}, 'Khách Đã Lưu Trữ', '0922000222', NULL, 1, {now.AddDays(-1)}),
                    ({nullScopeLeaderId}, {weddingId}, {nullScopePartyId}, 'Khách Legacy Null Scope', NULL, NULL, 1, NULL),
                    ({uninvitedLeaderId}, {weddingId}, {uninvitedPartyId}, 'Nhóm Chưa Mời Tiệc Nào', '0933000333', NULL, 1, NULL);

                INSERT INTO inviteme.reception_invitations ("Id", "WeddingId", "WeddingGuestId", "InvitationToken", "GiftTransferCode", "Version", "ArchivedAt", reception_id)
                VALUES
                    ({singleInvId}, {weddingId}, {singlePartyId}, {singleToken}, 'MGSINGLE01', 1, NULL, {recAId}),
                    ({invAId}, {weddingId}, {sharedPartyId}, {invAToken}, 'MGSHAREDA1', 1, NULL, {recAId}),
                    ({invBId}, {weddingId}, {sharedPartyId}, NULL, 'MGSHAREDB2', 1, NULL, {recBId}),
                    ({archivedInvId}, {weddingId}, {archivedPartyId}, NULL, NULL, 2, {now.AddDays(-1)}, {recAId}),
                    ({nullScopeInvId}, {weddingId}, {nullScopePartyId}, {nullScopeToken}, NULL, 1, NULL, NULL);

                INSERT INTO inviteme.invitation_slots ("Id", "WeddingId", "PartyId", "ReceptionId", "InvitationId", "PersonGuestId", "Position", "ParticipantId", "DisplayLabel", "Role", "AttendanceStatus", "ArchivedAt")
                VALUES
                    ({singleSlot1Id}, {weddingId}, {singlePartyId}, {recAId}, {singleInvId}, {singleLeaderId}, 1, {singleSlot1Id}, '', 'PRIMARY', 'ATTENDING', NULL),
                    ({singleSlot2Id}, {weddingId}, {singlePartyId}, {recAId}, {singleInvId}, NULL, 2, NULL, '', 'UNASSIGNED', 'PENDING', NULL),
                    ({slotA1Id}, {weddingId}, {sharedPartyId}, {recAId}, {invAId}, {sharedLeaderId}, 1, {slotA1Id}, '', 'PRIMARY', 'ATTENDING', NULL),
                    ({slotA2Id}, {weddingId}, {sharedPartyId}, {recAId}, {invAId}, {lanId}, 2, {slotA2Id}, '', 'COMPANION', 'ATTENDING', NULL),
                    ({slotB1Id}, {weddingId}, {sharedPartyId}, {recBId}, {invBId}, {sharedLeaderId}, 1, {slotB1Id}, '', 'PRIMARY', 'ATTENDING', NULL),
                    ({slotB2Id}, {weddingId}, {sharedPartyId}, {recBId}, {invBId}, {hungId}, 2, {slotB2Id}, '', 'COMPANION', 'ATTENDING', NULL),
                    ({archivedSlotId}, {weddingId}, {archivedPartyId}, {recAId}, {archivedInvId}, {archivedLeaderId}, 1, {archivedSlotId}, '', 'PRIMARY', 'PENDING', {now.AddDays(-1)}),
                    ({nullScopeSlotId}, {weddingId}, {nullScopePartyId}, NULL, {nullScopeInvId}, {nullScopeLeaderId}, 1, {nullScopeSlotId}, '', 'PRIMARY', 'PENDING', NULL);

                INSERT INTO inviteme.rsvp_responses (id, wedding_id, guest_id, status, confirmed_party_size, maybe_party_size, version, submitted_at, updated_at, reception_id, response_payload)
                VALUES
                    ({singleRsvpId}, {weddingId}, {singleInvId}, 'ATTENDING', 1, 0, 1, {now}, {now}, {recAId}, NULL),
                    ({rsvpAId}, {weddingId}, {invAId}, 'ATTENDING', 2, 0, 1, {now}, {now}, {recAId}, NULL),
                    ({rsvpBId}, {weddingId}, {invBId}, 'ATTENDING', 2, 0, 1, {now}, {now}, {recBId}, CAST({responsePayloadB} AS jsonb));

                INSERT INTO inviteme.rsvp_change_requests (id, wedding_id, guest_id, payload, reason, status, requested_at, reception_id)
                VALUES ({pendingReqBId}, {weddingId}, {invBId}, CAST({pendingPayloadB} AS jsonb), 'EXTRA_PEOPLE', 'PENDING', {now}, {recBId});

                INSERT INTO inviteme.seating_tables ("Id", "WeddingId", "Name", "Capacity", reception_id)
                VALUES ({tableAId}, {weddingId}, 'Bàn Gia Đình 01', 10, {recAId});

                INSERT INTO inviteme.seat_assignments ("PlaceId", "TableId", "SeatNumber")
                VALUES
                    ({singleSlot1Id}, {tableAId}, 1),
                    ({slotA1Id}, {tableAId}, 2),
                    ({slotA2Id}, {tableAId}, 3);

                INSERT INTO inviteme.guest_check_ins ("Id", "WeddingId", "GuestId", "PlaceId", "ParticipantId", "CheckedInAt", "CheckedInBy", "Kind", reception_id)
                VALUES
                    ({checkInSingleId}, {weddingId}, {singleInvId}, {singleSlot1Id}, {singleSlot1Id}, {now}, {ownerId}, 'INVITED', {recAId}),
                    ({checkInSharedAId}, {weddingId}, {invAId}, {slotA1Id}, {slotA1Id}, {now}, {ownerId}, 'INVITED', {recAId});

                INSERT INTO inviteme.gifts (id, wedding_id, guest_id, giver_name, method, amount_received, message, message_public, status, confirmation, recorded_by, created_at, expires_at, paid_at, reception_id)
                VALUES
                    ({giftSingleId}, {weddingId}, {singleInvId}, 'Phạm Hoàng Nam', 'CASH', 500000, 'Chúc mừng', FALSE, 'PAID', 'MANUAL', {ownerId}, {now}, {now.AddDays(30)}, {now}, {recAId}),
                    ({giftSharedAId}, {weddingId}, {invAId}, 'Nguyễn Văn Minh', 'CASH', 1000000, 'Mừng tiệc A', FALSE, 'PAID', 'MANUAL', {ownerId}, {now}, {now.AddDays(30)}, {now}, {recAId}),
                    ({giftSharedBId}, {weddingId}, {invBId}, 'Nguyễn Văn Minh', 'CASH', 800000, 'Mừng tiệc B', FALSE, 'PAID', 'MANUAL', {ownerId}, {now}, {now.AddDays(30)}, {now}, {recBId});

                INSERT INTO inviteme.invitation_send_batches (id, wedding_id, requested_by, idempotency_key, request_hash, subject, content_template, channels, reception_id)
                VALUES ({sendBatchAId}, {weddingId}, {ownerId}, 's3-batch-a', 'hash-a', 'Thiệp mời', 'Mời dự tiệc', 'SMS', {recAId});

                INSERT INTO inviteme.invitation_send_jobs (id, batch_id, wedding_id, reception_invitation_id, party_id, channel, recipient, subject, content, rsvp_link, qr_link, status, sent_at, reception_id)
                VALUES
                    ({sendJobSingleId}, {sendBatchAId}, {weddingId}, {singleInvId}, {singlePartyId}, 'SMS', '0911000111', 'Thiệp mời', 'Mời dự', '/invite/x', '/qr/x', 'SENT', {now}, {recAId}),
                    ({sendJobSharedAId}, {sendBatchAId}, {weddingId}, {invAId}, {sharedPartyId}, 'SMS', '0905555666', 'Thiệp mời', 'Mời dự', '/invite/y', '/qr/y', 'SENT', {now}, {recAId});

                INSERT INTO inviteme.revoked_invitation_tokens ("TokenDigest", "SourceReceptionId", "RevokedAt")
                VALUES ({revokedDigest}, {recAId}, {now});
                """);

            var beforeSnapshot = await CaptureTotalsAsync(db, weddingId, recAId, recBId);

            // 2. Run full migration up to Sprint 3 HEAD!
            await db.Database.MigrateAsync();

            var afterSnapshot = await CaptureTotalsAsync(db, weddingId, recAId, recBId);

            // S3.1 Reconciliation assertions: operational totals MUST be 100% identical before & after!
            Assert.Equal(beforeSnapshot.TotalActiveSlots, afterSnapshot.TotalActiveSlots);
            Assert.Equal(beforeSnapshot.RecAActiveSlots, afterSnapshot.RecAActiveSlots);
            Assert.Equal(beforeSnapshot.RecBActiveSlots, afterSnapshot.RecBActiveSlots);
            Assert.Equal(beforeSnapshot.NullScopeActiveSlots, afterSnapshot.NullScopeActiveSlots);
            Assert.Equal(beforeSnapshot.AttendingSlots, afterSnapshot.AttendingSlots);
            Assert.Equal(beforeSnapshot.RsvpResponses, afterSnapshot.RsvpResponses);
            Assert.Equal(beforeSnapshot.PendingRequests, afterSnapshot.PendingRequests);
            Assert.Equal(beforeSnapshot.SeatAssignments, afterSnapshot.SeatAssignments);
            Assert.Equal(beforeSnapshot.CheckIns, afterSnapshot.CheckIns);
            Assert.Equal(beforeSnapshot.GiftCount, afterSnapshot.GiftCount);
            Assert.Equal(2_300_000m, afterSnapshot.GiftTotalVnd);
            Assert.Equal(beforeSnapshot.GiftTotalVnd, afterSnapshot.GiftTotalVnd);
            Assert.Equal(beforeSnapshot.SendJobs, afterSnapshot.SendJobs);
            Assert.Equal(beforeSnapshot.RevokedTokens, afterSnapshot.RevokedTokens);

            // Verify zero orphaned FKs & exact local Party isolation
            var invARow = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Include(x => x.Party).AsNoTracking().SingleAsync(x => x.Id == invAId);
            var invBRow = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Include(x => x.Party).AsNoTracking().SingleAsync(x => x.Id == invBId);
            Assert.NotEqual(invARow.PartyId, invBRow.PartyId);
            Assert.Equal(recAId, invARow.Party!.ReceptionId);
            Assert.Equal(recBId, invBRow.Party!.ReceptionId);
            Assert.NotNull(invBRow.InvitationToken); // Backfilled single-reception token for B

            var membersA = await db.Set<Guest>().AsNoTracking().Where(g => g.PartyId == invARow.PartyId).Select(g => g.FullName).OrderBy(n => n).ToListAsync();
            var membersB = await db.Set<Guest>().AsNoTracking().Where(g => g.PartyId == invBRow.PartyId).Select(g => g.FullName).OrderBy(n => n).ToListAsync();
            Assert.Equal(["Nguyễn Văn Minh", "Trần Thị Lan"], membersA);
            Assert.Equal(["Bạn Đi Thêm Tiệc B", "Lê Văn Hùng", "Nguyễn Văn Minh"], membersB);

            // Unallocated member isolated in controlled legacy null-scope Party (not leaked into A or B!)
            var unallocatedRow = await db.Set<Guest>().AsNoTracking().SingleAsync(g => g.Id == unallocatedId);
            var isolatedParty = await db.Set<Party>().AsNoTracking().SingleAsync(p => p.Id == unallocatedRow.PartyId);
            Assert.Null(isolatedParty.ReceptionId);
            Assert.NotEqual(invARow.PartyId, isolatedParty.Id);
            Assert.NotEqual(invBRow.PartyId, isolatedParty.Id);

            var reconciliations = await db.Set<PartyMigrationReconciliation>().AsNoTracking()
                .Where(r => r.WeddingId == weddingId)
                .ToListAsync();
            Assert.Contains(reconciliations, r => r.Kind == "SINGLE_ASSIGNED");
            Assert.Contains(reconciliations, r => r.Kind == "SPLIT_PRIMARY");
            Assert.Contains(reconciliations, r => r.Kind == "SPLIT_CLONED");
            Assert.Contains(reconciliations, r => r.Kind == "UNALLOCATED_MEMBER_ISOLATED");
            Assert.Contains(reconciliations, r => r.Kind == "LEGACY_NULL_SCOPE");

            var reportPath = Environment.GetEnvironmentVariable("INVITEME_S3_RECONCILIATION_PATH");
            if (!string.IsNullOrWhiteSpace(reportPath))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
                await File.WriteAllTextAsync(reportPath, JsonSerializer.Serialize(new
                {
                    capturedAtUtc = DateTimeOffset.UtcNow,
                    before = beforeSnapshot,
                    after = afterSnapshot,
                    reconciliationKinds = reconciliations.GroupBy(r => r.Kind).ToDictionary(g => g.Key, g => g.Count())
                }, JsonWeb));
            }

            // 3. S3.2 — Test API & public links on the upgraded DB!
            await using var factory = new DatabaseApiFactory(
                db.Database.GetConnectionString()!,
                additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });

            using var guestClient = factory.CreateHttpsClient();
            using var hostClient = await CoHostPermissionTests.SignIn(factory, "s3-upgraded-owner");
            var hostAccount = (await hostClient.GetFromJsonAsync<InviteMe.Application.Features.Identity.Accounts.AccountDto>("/api/auth/me"))!;
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE inviteme.weddings SET owner_user_id = {hostAccount.Id} WHERE id = {weddingId}");
            await PlanApiTests.UseBasicPlan(db, weddingId);
            await PlanApiTests.SetReceptionLimit(db, Plan.Basic, 5);

            // Create a brand-new Reception C and a new A+ guest in C -> legacy shared link MUST NOT expose C!
            var createRecCRes = await hostClient.PostAsJsonAsync(
                $"/api/weddings/{weddingId}/receptions",
                new CreateReception("Tiệc After Party", InvitationTitle: "After Party", MaxCapacity: 100));
            Assert.Equal(HttpStatusCode.Created, createRecCRes.StatusCode);
            var recC = (await createRecCRes.Content.ReadFromJsonAsync<ReceptionDto>())!;

            using var createNewGuestReq = new HttpRequestMessage(HttpMethod.Post, $"/api/weddings/{weddingId}/receptions/{recAId}/guest-planning/guests")
            {
                Content = JsonContent.Create(new CreatePlanningGuest("Khách Mới A+", ExpectedPeople: 2, Phone: "0988777666"))
            };
            createNewGuestReq.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            var createdNewGuestRes = await hostClient.SendAsync(createNewGuestReq);
            Assert.Equal(HttpStatusCode.Created, createdNewGuestRes.StatusCode);
            var createdNewGuest = (await createdNewGuestRes.Content.ReadFromJsonAsync<PlanningGuestDto>())!;
            var newGuestToken = createdNewGuest.InvitationPath!.Split('/').Last();

            // Revoked token MUST remain 404
            var revokedRes = await guestClient.GetAsync($"/api/rsvp/{revokedRaw}/hub");
            Assert.Equal(HttpStatusCode.NotFound, revokedRes.StatusCode);

            // Legacy shared A/B link opens ONLY A & B (never C!), shows unified canonical roster, allows member add & RSVP edit
            var legacyHubRes = await guestClient.GetAsync($"/api/rsvp/{sharedPartyToken}/hub");
            Assert.Equal(HttpStatusCode.OK, legacyHubRes.StatusCode);
            var legacyHub = (await legacyHubRes.Content.ReadFromJsonAsync<RsvpHubDto>())!;
            Assert.Equal(2, legacyHub.Receptions.Count);
            Assert.DoesNotContain(legacyHub.Receptions, r => r.ReceptionId == recC.Id);
            Assert.Contains(legacyHub.KnownCompanions, c => c.FullName == "Trần Thị Lan");
            Assert.Contains(legacyHub.KnownCompanions, c => c.FullName == "Lê Văn Hùng");
            Assert.DoesNotContain(legacyHub.KnownCompanions, c => c.FullName == "Người Chưa Phân Bổ");

            // Host approves the pre-migration pending EXTRA_PEOPLE request on Reception B!
            var approvePendingRes = await hostClient.PostAsync(
                $"/api/weddings/{weddingId}/receptions/{recBId}/rsvps/requests/{pendingReqBId}/approve",
                null);
            Assert.True(approvePendingRes.IsSuccessStatusCode, await approvePendingRes.Content.ReadAsStringAsync());
            var approvedDto = (await approvePendingRes.Content.ReadFromJsonAsync<RsvpDto>())!;
            Assert.Equal(3, approvedDto.PartySize);

            // Guest adds a new companion via legacy shared link and updates Reception A RSVP
            var addMemberRes = await guestClient.PostAsJsonAsync(
                $"/api/rsvp/{sharedPartyToken}/members/batch",
                new CreateRsvpMembers([new(Guid.NewGuid(), "Nguyễn Bé Mới")]));
            Assert.True(addMemberRes.IsSuccessStatusCode, await addMemberRes.Content.ReadAsStringAsync());

            var updateARes = await guestClient.PutAsJsonAsync(
                $"/api/rsvp/{sharedPartyToken}/receptions/{invAId}",
                new SubmitRsvp(
                    1,
                    "ATTENDING",
                    2,
                    Note: "Cập nhật qua link cũ",
                    Attendees:
                    [
                        new RsvpAttendee(null, null, "ATTENDING", legacyHub.LeaderGuestId),
                        new RsvpAttendee(null, null, "ATTENDING", legacyHub.KnownCompanions.Single(c => c.FullName == "Trần Thị Lan").GuestId)
                    ]));
            Assert.True(updateARes.IsSuccessStatusCode, await updateARes.Content.ReadAsStringAsync());

            // New A+ token on Reception A sees ONLY Reception A and rejects submitting to Reception B!
            var newHubRes = await guestClient.GetAsync($"/api/rsvp/{newGuestToken}/hub");
            Assert.Equal(HttpStatusCode.OK, newHubRes.StatusCode);
            var newHub = (await newHubRes.Content.ReadFromJsonAsync<RsvpHubDto>())!;
            Assert.Single(newHub.Receptions);
            Assert.Equal(recAId, newHub.Receptions[0].ReceptionId);

            var crossSubmitRes = await guestClient.PostAsJsonAsync(
                $"/api/rsvp/{newGuestToken}/receptions/{invBId}",
                new SubmitRsvp(0, "DECLINED", Attendees: []));
            Assert.Equal(HttpStatusCode.NotFound, crossSubmitRes.StatusCode);
        });

    [PostgreSqlFact]
    public Task S3_3_CrossReceptionWritesBlockedByApiAndDatabase_AndTransactionRollsBackCleanly() =>
        SchemaV2MigrationTests.InDatabase(async db =>
        {
            await db.Database.MigrateAsync();
            await using var factory = new DatabaseApiFactory(
                db.Database.GetConnectionString()!,
                additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });

            using var owner = await CoHostPermissionTests.SignIn(factory, "s3-cross-write-owner");
            var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "s3-cross-write");
            await PlanApiTests.UseBasicPlan(db, wedding.Id);
            await PlanApiTests.SetReceptionLimit(db, Plan.Basic, 3);

            var recA = await (await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new CreateReception("Tiệc A", MaxCapacity: 100))).Content.ReadFromJsonAsync<ReceptionDto>();
            var recB = await (await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new CreateReception("Tiệc B", MaxCapacity: 100))).Content.ReadFromJsonAsync<ReceptionDto>();

            using var createReq = new HttpRequestMessage(HttpMethod.Post, $"/api/weddings/{wedding.Id}/receptions/{recA!.Id}/guest-planning/guests")
            {
                Content = JsonContent.Create(new CreatePlanningGuest("Trần Quốc Tuấn", ExpectedPeople: 2, Phone: "0909123456"))
            };
            createReq.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            var guestA = await (await owner.SendAsync(createReq)).Content.ReadFromJsonAsync<PlanningGuestDto>();
            var partyAId = guestA!.PartyId!.Value;

            // 1. API attempt to allocate Party A onto Reception B MUST fail with 422 CROSS_RECEPTION_PARTY_FORBIDDEN
            var crossApiRes = await owner.PutAsJsonAsync(
                $"/api/weddings/{wedding.Id}/guest-planning/wedding-guests/{partyAId}/receptions",
                new SetWeddingGuestReceptions([new(recA.Id, 2), new(recB!.Id, 2)], 1));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, crossApiRes.StatusCode);
            Assert.Contains("CROSS_RECEPTION_PARTY_FORBIDDEN", await crossApiRes.Content.ReadAsStringAsync());

            // 2. Direct DB attempt to insert a ReceptionInvitation in RecB referencing Party A MUST be rejected by PostgreSQL trigger/index
            var badInvId = Guid.NewGuid();
            await Assert.ThrowsAsync<PostgresException>(async () =>
            {
                await using var tx = await db.Database.BeginTransactionAsync();
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO inviteme.reception_invitations ("Id", "WeddingId", "WeddingGuestId", "Version", reception_id)
                    VALUES ({badInvId}, {wedding.Id}, {partyAId}, 1, {recB.Id});
                    """);
                await tx.CommitAsync();
            });

            // Verify rollback left 0 partial rows in RecB
            var recBInvCount = await db.Set<ReceptionInvitation>().IgnoreQueryFilters()
                .CountAsync(i => i.WeddingId == wedding.Id && EF.Property<Guid?>(i, "ReceptionId") == recB.Id);
            Assert.Equal(0, recBInvCount);

            // 3. Direct DB attempt to move Party A's reception_id to RecB while its invitation belongs to RecA MUST also be rejected by PostgreSQL!
            await Assert.ThrowsAsync<PostgresException>(async () =>
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE inviteme.parties SET reception_id = {recB.Id} WHERE "Id" = {partyAId};
                    """);
            });
        });

    private sealed record ReconciliationTotals(
        int TotalActiveSlots,
        int RecAActiveSlots,
        int RecBActiveSlots,
        int NullScopeActiveSlots,
        int AttendingSlots,
        int RsvpResponses,
        int PendingRequests,
        int SeatAssignments,
        int CheckIns,
        int GiftCount,
        decimal GiftTotalVnd,
        int SendJobs,
        int RevokedTokens);

    private static async Task<ReconciliationTotals> CaptureTotalsAsync(InviteMeDbContext db, Guid weddingId, Guid recAId, Guid recBId)
    {
        var totalActiveSlots = await ScalarIntAsync(db, $"""SELECT count(*)::int AS "Value" FROM inviteme.invitation_slots WHERE "WeddingId" = {weddingId} AND "ArchivedAt" IS NULL""");
        var recASlots = await ScalarIntAsync(db, $"""SELECT count(*)::int AS "Value" FROM inviteme.invitation_slots WHERE "WeddingId" = {weddingId} AND "ReceptionId" = {recAId} AND "ArchivedAt" IS NULL""");
        var recBSlots = await ScalarIntAsync(db, $"""SELECT count(*)::int AS "Value" FROM inviteme.invitation_slots WHERE "WeddingId" = {weddingId} AND "ReceptionId" = {recBId} AND "ArchivedAt" IS NULL""");
        var nullSlots = await ScalarIntAsync(db, $"""SELECT count(*)::int AS "Value" FROM inviteme.invitation_slots WHERE "WeddingId" = {weddingId} AND "ReceptionId" IS NULL AND "ArchivedAt" IS NULL""");
        var attending = await ScalarIntAsync(db, $"""SELECT count(*)::int AS "Value" FROM inviteme.invitation_slots WHERE "WeddingId" = {weddingId} AND "ArchivedAt" IS NULL AND "AttendanceStatus" = 'ATTENDING'""");
        var rsvps = await ScalarIntAsync(db, $"""SELECT count(*)::int AS "Value" FROM inviteme.rsvp_responses WHERE wedding_id = {weddingId}""");
        var pending = await ScalarIntAsync(db, $"""SELECT count(*)::int AS "Value" FROM inviteme.rsvp_change_requests WHERE wedding_id = {weddingId} AND status = 'PENDING'""");
        var seats = await ScalarIntAsync(db, $"""SELECT count(*)::int AS "Value" FROM inviteme.seat_assignments sa JOIN inviteme.seating_tables st ON st."Id" = sa."TableId" WHERE st."WeddingId" = {weddingId}""");
        var checkIns = await ScalarIntAsync(db, $"""SELECT count(*)::int AS "Value" FROM inviteme.guest_check_ins WHERE "WeddingId" = {weddingId}""");
        var giftCount = await ScalarIntAsync(db, $"""SELECT count(*)::int AS "Value" FROM inviteme.gifts WHERE wedding_id = {weddingId}""");
        var giftSum = await db.Database.SqlQuery<decimal>($"""SELECT COALESCE(sum(amount_received), 0)::numeric AS "Value" FROM inviteme.gifts WHERE wedding_id = {weddingId}""").SingleAsync();
        var jobs = await ScalarIntAsync(db, $"""SELECT count(*)::int AS "Value" FROM inviteme.invitation_send_jobs WHERE wedding_id = {weddingId}""");
        var revoked = await ScalarIntAsync(db, $"""SELECT count(*)::int AS "Value" FROM inviteme.revoked_invitation_tokens WHERE "SourceReceptionId" IN ({recAId}, {recBId})""");
        return new(totalActiveSlots, recASlots, recBSlots, nullSlots, attending, rsvps, pending, seats, checkIns, giftCount, giftSum, jobs, revoked);
    }

    private static Task<int> ScalarIntAsync(InviteMeDbContext db, FormattableString sql) =>
        db.Database.SqlQuery<int>(sql).SingleAsync();

    private static string NewHexToken() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
}
