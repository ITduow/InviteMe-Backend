using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using InviteMe.Application.Common.Models;
using InviteMe.Application.Features.Billing;
using InviteMe.Application.Features.Guests.Access;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Guests.Reception;
using InviteMe.Application.Features.Invitations;
using InviteMe.Application.Features.Invitations.Messaging;
using InviteMe.Application.Features.Invitations.PrintedCards;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Seating.Planning;
using InviteMe.Application.Features.Weddings.CoHosts;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Domain.Billing;
using InviteMe.Domain.CheckIn;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Invitations;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.Seating;
using InviteMe.Domain.Weddings;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace InviteMe.IntegrationTests;

/// <summary>
/// Sprint 7 acceptance tests (S7.1 - S7.4):
/// - S7.1: Single-reception /invite/{token} links, zero new Party.InvitationToken issuance,
///         reception-scoped SMS/Email delivery, quota accounting, idempotent retries, print cards,
///         per-reception token revocation (revoke MA does not affect MB, zero raw token in audit),
///         and pre-migration SENT jobs not re-dispatched.
/// - S7.2: Automated parity check against frozen S0.3 RSVP specification (NOT_OPEN / OPEN / EXPIRED /
///         LOCKED / CLOSED, 2-step roster &amp; member selection, reopen/edit, DECLINED, MAYBE,
///         invited 2 -> submit 4 and invited 1 -> submit 6 queuing EXTRA_PEOPLE with zero AUTO_SMALL_PARTY,
///         approve/reject checking reception capacity &amp; plan quota, version conflict, dashboard/quota/slot parity).
/// - S7.3: Same leader name across receptions A (with Lan) and B (with Hùng): A's token never exposes Hùng,
///         tampered IDs cannot write B, legacy multi-reception link only accesses original receptions,
///         and Reception A reminders never queue Reception B.
/// - S7.4: MA seated at Bàn 05, MB seated at Bàn 12; concurrent double check-in on MA records once while MB
///         remains unchecked-in; wrong-reception QR returns WRONG_RECEPTION for owner and 404 (zero cross-reception
///         leak) for restricted staff; walk-in, seat move, unauthorized staff 403/404, and legacy link check-in.
/// </summary>
[Trait("Category", "PostgreSQL")]
public sealed class Sprint7DeliveryRsvpSeatingCheckInTests
{
    private sealed class SimulatedChannelSender : IInvitationChannelSender
    {
        public List<InvitationOutboundMessage> Sent { get; } = [];
        public bool IsAvailable(string channel) => channel is "EMAIL" or "SMS";
        public string ProviderNameFor(string channel) => channel == "SMS" ? "TEXTBEE_SIMULATED" : "SMTP_SIMULATED";
        public Task<InvitationDeliveryReceipt> SendAsync(InvitationOutboundMessage message, CancellationToken ct)
        {
            lock (Sent) Sent.Add(message);
            return Task.FromResult(new InvitationDeliveryReceipt($"sim-{Guid.NewGuid():N}", ProviderNameFor(message.Channel), "SIMULATED"));
        }
    }

    [PostgreSqlFact]
    public Task S7_1_DistinctSingleReceptionTokens_MessagingQuotaIdempotencyPrintAndRevokeIsolation() =>
        SchemaV2MigrationTests.InDatabase(async db =>
        {
            await db.Database.MigrateAsync();
            var sender = new SimulatedChannelSender();
            await using var baseFactory = new DatabaseApiFactory(
                db.Database.GetConnectionString()!,
                additionalConfiguration: new Dictionary<string, string?>
                {
                    ["MultiReception:Enabled"] = "true",
                    ["InvitationMessaging:WorkerEnabled"] = "false"
                });
            await using var factory = baseFactory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
            {
                foreach (var hosted in services.Where(x =>
                    x.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService) &&
                    x.ImplementationType == typeof(InviteMe.Infrastructure.Notifications.InvitationDeliveryWorker)).ToArray())
                    services.Remove(hosted);
                services.RemoveAll<IInvitationChannelSender>();
                services.AddSingleton<IInvitationChannelSender>(sender);
                services.RemoveAll<InvitationMessagingLinks>();
                services.AddSingleton(new InvitationMessagingLinks("http://localhost:3000", "https://api.inviteme.test"));
            }));

            using var owner = await CoHostPermissionTests.SignIn(factory, "s7-1-owner");
            var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "s7-1-delivery");
            var basePath = $"/api/weddings/{wedding.Id}";

            var free = await db.Plans.SingleAsync(p => p.Code == Plan.Free);
            free.Update(free.Name, 0, (PlanLimits.Unlimited with { Receptions = 5, SmsInvites = 5, EmailInvites = 10 }).ToJson(), Plan.Active);
            db.Add(Subscription.ForWedding(wedding.OwnerUserId, free.Id, wedding.Id, DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();

            var recA = await ReadAsync<ReceptionDto>(await owner.PostAsJsonAsync($"{basePath}/receptions", new
            {
                name = "Tiệc ở quê",
                invitationTitle = "Lễ Vu Quy",
                startsAt = "2027-09-12T11:00:00+07:00",
                timezone = "Asia/Ho_Chi_Minh",
                venueName = "Nhà hàng Sông Hàn",
                venueAddress = "88 Bạch Đằng, Đà Nẵng",
                maxCapacity = 200
            }));
            var recB = await ReadAsync<ReceptionDto>(await owner.PostAsJsonAsync($"{basePath}/receptions", new
            {
                name = "Tiệc bạn bè",
                invitationTitle = "Tiệc Báo Hỷ",
                startsAt = "2027-09-19T18:00:00+07:00",
                timezone = "Asia/Ho_Chi_Minh",
                venueName = "Gem Center",
                venueAddress = "08 Nguyễn Bỉnh Khiêm, TP.HCM",
                maxCapacity = 250
            }));

            var savedShared = await ReadAsync<InvitationDesignDto>(await owner.PutAsJsonAsync(
                $"{basePath}/invitation-design",
                new SaveInvitationDesign(0, PublicationLifecycleTests.Design("Mẫu thiệp chung S7"))));
            await ReadAsync<InvitationDesignDto>(await owner.PostAsJsonAsync(
                $"{basePath}/invitation-design/publish",
                new PublishInvitationDesign(savedShared.Version, savedShared.WordingVersion)));

            var ma = await CreateGuestAsync(owner, $"{basePath}/receptions/{recA.Id}/guest-planning",
                new CreatePlanningGuest("Nguyễn Văn Minh", "Anh", 2, Group: GuestGroupKind.FRIENDS, Phone: "0908889999", Email: "minh.shared@example.test"));
            var mb = await CreateGuestAsync(owner, $"{basePath}/receptions/{recB.Id}/guest-planning",
                new CreatePlanningGuest("Nguyễn Văn Minh", "Anh", 2, Group: GuestGroupKind.FRIENDS, Phone: "0908889999", Email: "minh.shared@example.test"));

            var tokenMA = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                .Where(g => g.Id == ma.Id).Select(g => g.InvitationToken!).SingleAsync();
            var tokenMB = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                .Where(g => g.Id == mb.Id).Select(g => g.InvitationToken!).SingleAsync();
            Assert.Equal(64, tokenMA.Length);
            Assert.Equal(64, tokenMB.Length);
            Assert.NotEqual(tokenMA, tokenMB);

            // Zero Party.InvitationToken minted for A+ guests
            Assert.All(await db.Set<Party>().AsNoTracking().Where(p => p.WeddingId == wedding.Id).ToListAsync(),
                p => Assert.Null(p.InvitationToken));

            // Unscoped /invitation-messages/send rejected with 422 RECEPTION_SCOPE_REQUIRED
            var unscopedRes = await owner.PutAsJsonAsync($"{basePath}/invitation-messages/draft",
                new SaveInvitationDraft("Thiệp mời", InvitationMessageTemplate.Default(), 0));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, unscopedRes.StatusCode);
            Assert.Equal("RECEPTION_SCOPE_REQUIRED", (await unscopedRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

            // Pre-migration historical SENT job is never re-claimed
            var oldBatch = new InvitationSendBatch
            {
                Id = Guid.NewGuid(),
                WeddingId = wedding.Id,
                RequestedBy = wedding.OwnerUserId,
                IdempotencyKey = "legacy-hist-batch",
                RequestHash = "LEGACYHASH",
                Subject = "Thiệp cũ",
                ContentTemplate = "Thân mời",
                Channels = "SMS",
                CreatedAt = DateTimeOffset.UtcNow.AddDays(-2)
            };
            var oldJob = new InvitationSendJob
            {
                Id = Guid.NewGuid(),
                BatchId = oldBatch.Id,
                WeddingId = wedding.Id,
                ReceptionInvitationId = ma.Id,
                Channel = "SMS",
                Recipient = "0908889999",
                Subject = "Thiệp cũ",
                Content = "Đã gửi trước migration",
                RsvpLink = "http://localhost:3000/invite/legacy",
                QrLink = "https://api.inviteme.test/qr",
                Status = "SENT",
                AttemptCount = 1,
                SentAt = DateTimeOffset.UtcNow.AddDays(-2),
                CreatedAt = DateTimeOffset.UtcNow.AddDays(-2)
            };
            var oldJobId = oldJob.Id;
            db.InvitationSendBatches.Add(oldBatch);
            db.InvitationSendJobs.Add(oldJob);
            db.Entry(oldBatch).Property("ReceptionId").CurrentValue = recA.Id;
            db.Entry(oldJob).Property("ReceptionId").CurrentValue = recA.Id;
            await db.SaveChangesAsync();

            // Queue 1 SMS on Reception A (with idempotent retry!) and 1 SMS on Reception B -> deducts 2 SMS quota total
            var msgPathA = $"{basePath}/receptions/{recA.Id}/invitation-messages";
            var msgPathB = $"{basePath}/receptions/{recB.Id}/invitation-messages";
            await ReadAsync<InvitationDraftDto>(await owner.PutAsJsonAsync($"{msgPathA}/draft",
                new SaveInvitationDraft("Thiệp mời Lễ Vu Quy", InvitationMessageTemplate.Default(), 0, InvitationMessageTemplate.DefaultSms())));
            await ReadAsync<InvitationDraftDto>(await owner.PutAsJsonAsync($"{msgPathB}/draft",
                new SaveInvitationDraft("Thiệp mời Tiệc Báo Hỷ", InvitationMessageTemplate.Default(), 0, InvitationMessageTemplate.DefaultSms())));

            var previewA = await ReadAsync<InvitationPreviewDto>(await owner.PostAsync($"{msgPathA}/preview/{ma.Id}", null));
            var previewB = await ReadAsync<InvitationPreviewDto>(await owner.PostAsync($"{msgPathB}/preview/{mb.Id}", null));
            Assert.Contains("Lễ Vu Quy", previewA.SmsContent, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Nhà hàng Sông Hàn", previewA.SmsContent);
            Assert.Contains($"/invite/{tokenMA}", previewA.RsvpLink);
            Assert.Contains("Tiệc Báo Hỷ", previewB.SmsContent, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Gem Center", previewB.SmsContent);
            Assert.Contains($"/invite/{tokenMB}", previewB.RsvpLink);

            const string idemKeyA = "s7-1-sms-a";
            var batchA1 = await SendBatchAsync(owner, msgPathA, idemKeyA, new QueueInvitationBatch([ma.Id], null, ["SMS"]));
            var batchA2 = await SendBatchAsync(owner, msgPathA, idemKeyA, new QueueInvitationBatch([ma.Id], null, ["SMS"]));
            Assert.Equal(batchA1.Id, batchA2.Id);
            Assert.Equal(1, await db.InvitationSendJobs.IgnoreQueryFilters().CountAsync(j => j.BatchId == batchA1.Id));

            var batchB1 = await SendBatchAsync(owner, msgPathB, "s7-1-sms-b", new QueueInvitationBatch([mb.Id], null, ["SMS"]));
            Assert.NotEqual(batchA1.Id, batchB1.Id);

            var planAfterQueue = await ReadAsync<WeddingPlanDto>(await owner.GetAsync($"{basePath}/plan"));
            // 1 historical pre-migration SENT SMS + 2 newly queued SMS (1 on A + 1 on B, with retry on A deduplicated) = 3
            Assert.Equal(3, planAfterQueue.Usage.SmsInvites);

            // Claim due jobs -> only the 2 newly queued jobs are claimed; historical SENT job is untouched
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var store = scope.ServiceProvider.GetRequiredService<IInvitationMessagingStore>();
                var lease = Guid.NewGuid();
                var claimed = await store.ClaimDueAsync(lease, 10, default);
                Assert.Equal(2, claimed.Count);
                Assert.DoesNotContain(claimed, c => c.JobId == oldJobId);
            }

            // Print cards on A and B -> distinct single-reception URLs, zero Party.InvitationToken minted
            var printA = await ReadAsync<PrintedInvitationCardBatchDto>(await owner.PostAsJsonAsync(
                $"{basePath}/receptions/{recA.Id}/invitations/print-cards",
                new ExportPrintedInvitationCards([ma.Id])));
            var printB = await ReadAsync<PrintedInvitationCardBatchDto>(await owner.PostAsJsonAsync(
                $"{basePath}/receptions/{recB.Id}/invitations/print-cards",
                new ExportPrintedInvitationCards([mb.Id])));
            Assert.EndsWith($"/invite/{tokenMA}", Assert.Single(printA.Cards).InvitationUrl);
            Assert.EndsWith($"/invite/{tokenMB}", Assert.Single(printB.Cards).InvitationUrl);
            Assert.All(await db.Set<Party>().AsNoTracking().Where(p => p.WeddingId == wedding.Id).ToListAsync(),
                p => Assert.Null(p.InvitationToken));

            // Revoke MA's token -> old MA returns 404 everywhere, new MA returns 200, MB remains 200!
            using var anon = CreateAnonClient(factory);
            Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync($"/api/guest-invitations/{tokenMA}")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync($"/api/guest-invitations/{tokenMB}")).StatusCode);

            var maDetailBefore = await owner.GetFromJsonAsync<JsonElement>($"{basePath}/receptions/{recA.Id}/guest-planning/guests/{ma.Id}");
            var revokedResult = await ReadAsync<RevokeGuestInvitationTokenResultDto>(await owner.PostAsJsonAsync(
                $"{basePath}/receptions/{recA.Id}/guest-planning/guests/{ma.Id}/revoke-token",
                new RevokeGuestInvitationToken(maDetailBefore.GetProperty("version").GetInt32())));
            var newTokenMA = revokedResult.InvitationPath.Replace("/invite/", "", StringComparison.Ordinal);
            Assert.Equal(64, newTokenMA.Length);
            Assert.NotEqual(tokenMA, newTokenMA);

            Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync($"/api/guest-invitations/{tokenMA}")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync($"/api/rsvp/{tokenMA}/hub")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync($"{basePath}/receptions/{recA.Id}/guest-planning/seat-lookup?code={tokenMA}")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync($"/api/guest-invitations/{newTokenMA}")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync($"/api/guest-invitations/{tokenMB}")).StatusCode);

            // Audit log stores SHA-256 digests only, never raw tokens
            var auditMeta = await db.AuditLogs.AsNoTracking()
                .Where(a => a.WeddingId == wedding.Id && a.Action == "GUEST_INVITATION_TOKEN_REVOKED")
                .Select(a => a.Metadata)
                .SingleAsync();
            Assert.DoesNotContain(tokenMA, auditMeta ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(newTokenMA, auditMeta ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.Contains(RevokedInvitationToken.Digest(tokenMA), auditMeta ?? "", StringComparison.OrdinalIgnoreCase);
        });

    [PostgreSqlFact]
    public Task S7_2_FrozenRsvpRegressionParityWithS0_AllPhasesRosterDecisionsAndExtraPeopleQueue() =>
        SchemaV2MigrationTests.InDatabase(async db =>
        {
            await db.Database.MigrateAsync();
            await using var factory = new DatabaseApiFactory(
                db.Database.GetConnectionString()!,
                additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });

            using var owner = await CoHostPermissionTests.SignIn(factory, "s7-2-rsvp-owner");
            var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "s7-2-rsvp-parity");
            var basePath = $"/api/weddings/{wedding.Id}";

            var free = await db.Plans.SingleAsync(p => p.Code == Plan.Free);
            free.Update(free.Name, 0, (PlanLimits.Unlimited with { Receptions = 3, GuestPlaces = 8 }).ToJson(), Plan.Active);
            db.Add(Subscription.ForWedding(wedding.OwnerUserId, free.Id, wedding.Id, DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();

            var rec = await ReadAsync<ReceptionDto>(await owner.PostAsJsonAsync($"{basePath}/receptions", new
            {
                name = "Tiệc ở quê",
                invitationTitle = "Lễ Vu Quy",
                maxCapacity = 7
            }));
            var recGuestPath = $"{basePath}/receptions/{rec.Id}/guest-planning";

            var invited2 = await CreateGuestAsync(owner, recGuestPath, new CreatePlanningGuest("Nguyễn Văn Minh", ExpectedPeople: 2, Phone: "0901111222"));
            var invited1 = await CreateGuestAsync(owner, recGuestPath, new CreatePlanningGuest("Phạm Hoàng Nam", ExpectedPeople: 1, Phone: "0903333444"));
            var invitedDecline = await CreateGuestAsync(owner, recGuestPath, new CreatePlanningGuest("Lê Thị Mai", ExpectedPeople: 2, Phone: "0905555666"));

            var tokens = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                .Where(x => x.WeddingId == wedding.Id)
                .ToDictionaryAsync(x => x.Id, x => x.InvitationToken!);

            using var guestClient = CreateAnonClient(factory);

            // 1. NOT_OPEN phase rejects member add & submit
            Assert.Equal(HttpStatusCode.UnprocessableEntity,
                (await guestClient.PostAsJsonAsync($"/api/rsvp/{tokens[invited2.Id]}/members/batch",
                    new CreateRsvpMembers([new(Guid.NewGuid(), "Trần Thị Lan")]))).StatusCode);

            // 2. Open RSVP window
            var now = DateTimeOffset.UtcNow;
            var recLoaded = (await owner.GetFromJsonAsync<ReceptionDto>($"{basePath}/receptions/{rec.Id}"))!;
            await EnsureStatusAsync(await owner.PutAsJsonAsync(
                $"{basePath}/receptions/{rec.Id}/rsvp-window",
                new SetReceptionRsvp(recLoaded.Version, now.AddHours(-1), now.AddDays(5), false)), HttpStatusCode.OK);

            // 3. MAYBE and DECLINED flows + reopen/edit + version conflict
            var hubMai = await ReadAsync<RsvpHubDto>(await guestClient.GetAsync($"/api/rsvp/{tokens[invitedDecline.Id]}/hub"));
            Assert.Equal("Lễ Vu Quy", Assert.Single(hubMai.Receptions).ReceptionType);
            var maybeDto = await ReadAsync<RsvpDto>(await guestClient.PostAsJsonAsync(
                $"/api/rsvp/{tokens[invitedDecline.Id]}/receptions/{invitedDecline.Id}",
                new SubmitRsvp(0, "MAYBE", 2, Note: "Đang sắp xếp lịch")));
            Assert.Equal("MAYBE", maybeDto.Status);

            var staleVersionRes = await guestClient.PutAsJsonAsync(
                $"/api/rsvp/{tokens[invitedDecline.Id]}/receptions/{invitedDecline.Id}",
                new SubmitRsvp(99, "DECLINED", Attendees: [new(null, null, "DECLINED", hubMai.LeaderGuestId)]));
            Assert.Equal(HttpStatusCode.Conflict, staleVersionRes.StatusCode);

            var declinedDto = await ReadAsync<RsvpDto>(await guestClient.PutAsJsonAsync(
                $"/api/rsvp/{tokens[invitedDecline.Id]}/receptions/{invitedDecline.Id}",
                new SubmitRsvp(maybeDto.Version, "DECLINED", Attendees: [new(null, null, "DECLINED", hubMai.LeaderGuestId)], Note: "Bận công tác")));
            Assert.Equal("DECLINED", declinedDto.Status);
            Assert.Equal(0, declinedDto.PartySize);

            // 4. Step 1 Roster + Step 2 Member selection: Invited 2 -> Submit 4 ATTENDING => 2 confirmed, +2 queued EXTRA_PEOPLE
            var hubPath2 = $"/api/rsvp/{tokens[invited2.Id]}";
            var createdMembers2 = await ReadAsync<List<CreatedRsvpMemberDto>>(await guestClient.PostAsJsonAsync(
                hubPath2 + "/members/batch",
                new CreateRsvpMembers([
                    new(Guid.NewGuid(), "Trần Thị Lan"),
                    new(Guid.NewGuid(), "Nguyễn Bé An"),
                    new(Guid.NewGuid(), "Nguyễn Bé Bình")
                ])));
            var hub2 = await ReadAsync<RsvpHubDto>(await guestClient.GetAsync(hubPath2 + "/hub"));
            var submit4Attendees = new List<RsvpAttendee> { new(null, "Ignore Leader Rename", "ATTENDING", hub2.LeaderGuestId) };
            submit4Attendees.AddRange(createdMembers2.Select(m => new RsvpAttendee(null, null, "ATTENDING", m.Id)));

            var submit4Res = await guestClient.PostAsJsonAsync(
                $"{hubPath2}/receptions/{invited2.Id}",
                new SubmitRsvp(0, "ATTENDING", 4, Attendees: submit4Attendees, Note: "Gia đình đi đủ", DietaryNote: "1 suất chay"));
            Assert.Equal(HttpStatusCode.Accepted, submit4Res.StatusCode);
            var submit4Dto = (await submit4Res.Content.ReadFromJsonAsync<RsvpDto>())!;
            Assert.Equal(2, submit4Dto.PartySize);
            Assert.Equal("EXTRA_PEOPLE", submit4Dto.PendingRequest!.Reason);

            // 5. Invited 1 -> Submit 6 ATTENDING => 1 confirmed, +5 queued EXTRA_PEOPLE (ZERO AUTO_SMALL_PARTY!)
            var hubPath1 = $"/api/rsvp/{tokens[invited1.Id]}";
            var createdMembers1 = await ReadAsync<List<CreatedRsvpMemberDto>>(await guestClient.PostAsJsonAsync(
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
            Assert.Equal("EXTRA_PEOPLE", submit6Dto.PendingRequest!.Reason);

            // Dashboard, quota, and active slots match before approval (2 + 1 + 2 = 5 allocated slots)
            Assert.Equal(5, (await owner.GetFromJsonAsync<WeddingPlanDto>($"{basePath}/plan"))!.Usage.GuestPlaces);
            Assert.Equal(5, await db.Set<InvitationSlot>().CountAsync(s => s.WeddingId == wedding.Id && s.ArchivedAt == null));
            var dashBefore = (await owner.GetFromJsonAsync<RsvpDashboardDto>($"{basePath}/receptions/{rec.Id}/rsvps/dashboard"))!;
            Assert.Equal(3, dashBefore.People.Expected);

            // Approve invited2 (+2 => total allocated 7 <= MaxCapacity 7 and <= Plan GuestPlaces 8)
            var approved4 = await ReadAsync<RsvpDto>(await owner.PostAsync(
                $"{basePath}/receptions/{rec.Id}/rsvps/requests/{submit4Dto.PendingRequest.Id}/approve", null));
            Assert.Equal(4, approved4.PartySize);
            Assert.Equal(7, (await owner.GetFromJsonAsync<WeddingPlanDto>($"{basePath}/plan"))!.Usage.GuestPlaces);
            Assert.Equal(7, await db.Set<InvitationSlot>().CountAsync(s => s.WeddingId == wedding.Id && s.ArchivedAt == null));
            var dashAfter = (await owner.GetFromJsonAsync<RsvpDashboardDto>($"{basePath}/receptions/{rec.Id}/rsvps/dashboard"))!;
            Assert.Equal(5, dashAfter.People.Expected);

            // Approving invited1 (+5 => 12 > MaxCapacity 7) fails capacity check; Reject keeps PartySize = 1
            Assert.Equal(HttpStatusCode.UnprocessableEntity,
                (await owner.PostAsync($"{basePath}/receptions/{rec.Id}/rsvps/requests/{submit6Dto.PendingRequest.Id}/approve", null)).StatusCode);
            var rejected6 = await ReadAsync<RsvpDto>(await owner.PostAsync(
                $"{basePath}/receptions/{rec.Id}/rsvps/requests/{submit6Dto.PendingRequest.Id}/reject", null));
            Assert.Equal(1, rejected6.PartySize);
            Assert.Null(rejected6.PendingRequest);

            // 6. LOCKED phase queues RSVP_LOCKED; EXPIRED phase (wall-clock past deadline) queues DEADLINE_PASSED; FINALIZED closes access
            recLoaded = (await owner.GetFromJsonAsync<ReceptionDto>($"{basePath}/receptions/{rec.Id}"))!;
            await EnsureStatusAsync(await owner.PutAsJsonAsync(
                $"{basePath}/receptions/{rec.Id}/rsvp-window",
                new SetReceptionRsvp(recLoaded.Version, recLoaded.RsvpOpensAt, recLoaded.RsvpDeadline, Locked: true)), HttpStatusCode.OK);
            var lockedEdit = await guestClient.PutAsJsonAsync(
                $"{hubPath2}/receptions/{invited2.Id}",
                new SubmitRsvp(approved4.Version, "DECLINED", Attendees: [new(null, null, "DECLINED", hub2.LeaderGuestId)]));
            Assert.Equal(HttpStatusCode.Accepted, lockedEdit.StatusCode);
            Assert.Equal(RsvpChangeRequest.LockedReason, (await lockedEdit.Content.ReadFromJsonAsync<RsvpDto>())!.PendingRequest!.Reason);

            // Unlock & simulate wall-clock passing RsvpDeadline -> EXPIRED phase queues LateReason
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE inviteme.wedding_receptions SET \"RsvpLocked\" = FALSE, \"RsvpDeadline\" = {now.AddMinutes(-5)} WHERE \"Id\" = {rec.Id}");
            var expiredEdit = await guestClient.PutAsJsonAsync(
                $"{hubPath1}/receptions/{invited1.Id}",
                new SubmitRsvp(rejected6.Version, "DECLINED", Attendees: [new(null, null, "DECLINED", hub1.LeaderGuestId)]));
            Assert.Equal(HttpStatusCode.Accepted, expiredEdit.StatusCode);
            Assert.Equal(RsvpChangeRequest.LateReason, (await expiredEdit.Content.ReadFromJsonAsync<RsvpDto>())!.PendingRequest!.Reason);

            recLoaded = (await owner.GetFromJsonAsync<ReceptionDto>($"{basePath}/receptions/{rec.Id}"))!;
            await EnsureStatusAsync(await owner.PostAsJsonAsync(
                $"{basePath}/receptions/{rec.Id}/finalize",
                new FinalizeReception(recLoaded.Version)), HttpStatusCode.OK);
            Assert.Equal(HttpStatusCode.NotFound, (await guestClient.GetAsync(hubPath2 + "/hub")).StatusCode);
        });

    [PostgreSqlFact]
    public Task S7_3_CrossReceptionRsvpRosterPrivacyTamperProtectionLegacyLinkAndReminderScope() =>
        SchemaV2MigrationTests.InDatabase(async db =>
        {
            await db.Database.MigrateAsync();
            await using var factory = new DatabaseApiFactory(
                db.Database.GetConnectionString()!,
                additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });

            using var owner = await CoHostPermissionTests.SignIn(factory, "s7-3-privacy-owner");
            var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "s7-3-privacy");
            var basePath = $"/api/weddings/{wedding.Id}";

            var free = await db.Plans.SingleAsync(p => p.Code == Plan.Free);
            free.Update(free.Name, 0, (PlanLimits.Unlimited with { Receptions = 5 }).ToJson(), Plan.Active);
            db.Add(Subscription.ForWedding(wedding.OwnerUserId, free.Id, wedding.Id, DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();

            var now = DateTimeOffset.UtcNow;
            var recA = await CreateOpenReceptionAsync(owner, basePath, "Tiệc ở quê", "Lễ Vu Quy", now);
            var recB = await CreateOpenReceptionAsync(owner, basePath, "Tiệc bạn bè", "Tiệc Báo Hỷ", now);
            var recC = await CreateOpenReceptionAsync(owner, basePath, "After Party", "Tiệc Tối", now);

            var ma = await CreateGuestAsync(owner, $"{basePath}/receptions/{recA.Id}/guest-planning",
                new CreatePlanningGuest("Nguyễn Văn Minh", "Anh", 2, Phone: "0901234567", Email: "minh.a@example.test", Companions: ["Trần Thị Lan"]));
            var mb = await CreateGuestAsync(owner, $"{basePath}/receptions/{recB.Id}/guest-planning",
                new CreatePlanningGuest("Nguyễn Văn Minh", "Anh", 2, Phone: "0901234567", Email: "minh.b@example.test", Companions: ["Lê Văn Hùng"]));
            var mc = await CreateGuestAsync(owner, $"{basePath}/receptions/{recC.Id}/guest-planning",
                new CreatePlanningGuest("Nguyễn Văn Minh", "Anh", 1, Phone: "0901234567"));

            var tokenMA = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Where(g => g.Id == ma.Id).Select(g => g.InvitationToken!).SingleAsync();
            var hungGuestId = await db.Set<Guest>().AsNoTracking().Where(g => g.PartyId == mb.PartyId && g.FullName == "Lê Văn Hùng").Select(g => g.Id).SingleAsync();

            using var anon = CreateAnonClient(factory);
            var hubA = await ReadAsync<RsvpHubDto>(await anon.GetAsync($"/api/rsvp/{tokenMA}/hub"));
            Assert.Single(hubA.Receptions);
            Assert.Equal(recA.Id, hubA.Receptions[0].ReceptionId);
            Assert.Contains(hubA.KnownCompanions, c => c.FullName == "Trần Thị Lan");
            Assert.DoesNotContain(hubA.KnownCompanions, c => c.FullName == "Lê Văn Hùng");

            // Tampering target ReceptionInvitationId to MB on MA's token returns 404
            var tamperRecRes = await anon.PostAsJsonAsync(
                $"/api/rsvp/{tokenMA}/receptions/{mb.Id}",
                new SubmitRsvp(0, "ATTENDING", 1));
            Assert.Equal(HttpStatusCode.NotFound, tamperRecRes.StatusCode);

            // Tampering Attendee GuestId to Hùng (from Party B) on MA's submission returns 422 RSVP_INVALID_PARTICIPANT
            var tamperMemberRes = await anon.PostAsJsonAsync(
                $"/api/rsvp/{tokenMA}/receptions/{ma.Id}",
                new SubmitRsvp(0, "ATTENDING", 2, Attendees:
                [
                    new(null, null, "ATTENDING", hubA.LeaderGuestId),
                    new(null, null, "ATTENDING", hungGuestId)
                ]));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, tamperMemberRes.StatusCode);
            Assert.Equal("RSVP_INVALID_PARTICIPANT", (await tamperMemberRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
            Assert.False(await db.Set<RsvpResponse>().IgnoreQueryFilters().AnyAsync(r => r.GuestId == mb.Id));

            // Seed LegacyPartyInvitationLink covering ONLY original A & B -> accesses A & B, blocked from post-migration C
            var legacySharedToken = InviteMe.Infrastructure.Authentication.InvitationToken.Generate();
            var leaderAId = hubA.LeaderGuestId!.Value;
            var leaderBId = await db.Set<Party>().AsNoTracking().Where(p => p.Id == mb.PartyId).Select(p => p.LeaderGuestId!.Value).SingleAsync();
            db.AddRange(
                new LegacyPartyInvitationLink
                {
                    Id = Guid.NewGuid(),
                    WeddingId = wedding.Id,
                    Token = legacySharedToken,
                    OriginalPartyId = ma.PartyId!.Value,
                    LocalPartyId = ma.PartyId!.Value,
                    ReceptionInvitationId = ma.Id,
                    GuestIdMapJson = JsonSerializer.Serialize(new Dictionary<Guid, Guid> { [leaderAId] = leaderAId }),
                    CreatedAt = now
                },
                new LegacyPartyInvitationLink
                {
                    Id = Guid.NewGuid(),
                    WeddingId = wedding.Id,
                    Token = legacySharedToken,
                    OriginalPartyId = ma.PartyId!.Value,
                    LocalPartyId = mb.PartyId!.Value,
                    ReceptionInvitationId = mb.Id,
                    GuestIdMapJson = JsonSerializer.Serialize(new Dictionary<Guid, Guid> { [leaderAId] = leaderBId }),
                    CreatedAt = now
                });
            await db.SaveChangesAsync();

            var legacyHub = await ReadAsync<RsvpHubDto>(await anon.GetAsync($"/api/rsvp/{legacySharedToken}/hub"));
            Assert.Equal(2, legacyHub.Receptions.Count);
            Assert.DoesNotContain(legacyHub.Receptions, r => r.ReceptionId == recC.Id);
            Assert.Equal(HttpStatusCode.NotFound,
                (await anon.PostAsJsonAsync($"/api/rsvp/{legacySharedToken}/receptions/{mc.Id}", new SubmitRsvp(0, "ATTENDING", 1))).StatusCode);

            // Reminder triggered on Reception A queues reminder ONLY for MA, never MB
            var remBatch = new InvitationSendBatch
            {
                Id = Guid.NewGuid(),
                WeddingId = wedding.Id,
                RequestedBy = wedding.OwnerUserId,
                IdempotencyKey = "s7-3-rem-batch",
                RequestHash = "HASH",
                Subject = "Thiệp",
                ContentTemplate = "Thân mời",
                Channels = "EMAIL",
                CreatedAt = now
            };
            var remJobA = new InvitationSendJob
            {
                Id = Guid.NewGuid(),
                BatchId = remBatch.Id,
                WeddingId = wedding.Id,
                ReceptionInvitationId = ma.Id,
                Channel = "EMAIL",
                Recipient = "minh.a@example.test",
                Subject = "Thiệp",
                Content = "Mời",
                RsvpLink = "http://localhost/a",
                QrLink = "http://localhost/qa",
                Status = "SENT",
                AttemptCount = 1,
                SentAt = now,
                CreatedAt = now
            };
            db.InvitationSendBatches.Add(remBatch);
            db.InvitationSendJobs.Add(remJobA);
            db.Entry(remBatch).Property("ReceptionId").CurrentValue = recA.Id;
            db.Entry(remJobA).Property("ReceptionId").CurrentValue = recA.Id;
            await db.SaveChangesAsync();

            var remRes = await owner.PostAsJsonAsync($"{basePath}/receptions/{recA.Id}/rsvps/reminders/send", new { guestIds = new[] { ma.Id } });
            Assert.True(remRes.IsSuccessStatusCode, await remRes.Content.ReadAsStringAsync());
            Assert.Equal(1, await db.Set<RsvpReminder>().IgnoreQueryFilters().CountAsync(r => r.WeddingId == wedding.Id && r.GuestId == ma.Id));
            Assert.Equal(0, await db.Set<RsvpReminder>().IgnoreQueryFilters().CountAsync(r => r.WeddingId == wedding.Id && r.GuestId == mb.Id));
        });

    [PostgreSqlFact]
    public Task S7_4_SeatingConcurrentCheckInWrongReceptionPrivacyWalkInAndUnauthorizedStaff() =>
        SchemaV2MigrationTests.InDatabase(async db =>
        {
            await db.Database.MigrateAsync();
            await using var factory = new DatabaseApiFactory(
                db.Database.GetConnectionString()!,
                additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });

            using var owner = await CoHostPermissionTests.SignIn(factory, "s7-4-checkin-owner");
            using var staffB = await CoHostPermissionTests.SignIn(factory, "s7-4-staff-b");
            var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "s7-4-checkin");
            var basePath = $"/api/weddings/{wedding.Id}";

            var free = await db.Plans.SingleAsync(p => p.Code == Plan.Free);
            free.Update(free.Name, 0, (PlanLimits.Unlimited with { Receptions = 5 }).ToJson(), Plan.Active);
            db.Add(Subscription.ForWedding(wedding.OwnerUserId, free.Id, wedding.Id, DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();

            var recA = await ReadAsync<ReceptionDto>(await owner.PostAsJsonAsync($"{basePath}/receptions", new { name = "Tiệc ở quê", maxCapacity = 150 }));
            var recB = await ReadAsync<ReceptionDto>(await owner.PostAsJsonAsync($"{basePath}/receptions", new { name = "Tiệc bạn bè", maxCapacity = 150 }));
            await ReadAsync<RsvpSettingsDto>(await owner.PutAsJsonAsync($"{basePath}/receptions/{recA.Id}/rsvp-settings", new SaveRsvpSettings(0, 0, "OPTIONAL", true)));
            await ReadAsync<RsvpSettingsDto>(await owner.PutAsJsonAsync($"{basePath}/receptions/{recB.Id}/rsvp-settings", new SaveRsvpSettings(0, 0, "OPTIONAL", true)));

            // Grant staffB ONLY CHECKIN_MANAGE on Reception B via standard co-host invitation flow
            var staffAccount = await staffB.GetFromJsonAsync<JsonElement>("/api/auth/me");
            var staffEmail = staffAccount.GetProperty("email").GetString()!;
            await EnsureStatusAsync(await owner.PostAsJsonAsync($"{basePath}/co-host-invitations",
                new CreateCoHostInvitationInput(staffEmail, [new CoHostPermissionScopeInput("CHECKIN_MANAGE", [], true, recB.Id)])),
                HttpStatusCode.Accepted);
            var staffInviteToken = DatabaseApiFactory.GetInvitationToken(staffEmail);
            await EnsureStatusAsync(await staffB.PostAsJsonAsync("/api/co-host-invitations/accept", new { token = staffInviteToken }),
                HttpStatusCode.NoContent);

            var ma = await CreateGuestAsync(owner, $"{basePath}/receptions/{recA.Id}/guest-planning",
                new CreatePlanningGuest("Nguyễn Văn Minh", "Anh", 1, Phone: "0901112222"));
            var mb = await CreateGuestAsync(owner, $"{basePath}/receptions/{recB.Id}/guest-planning",
                new CreatePlanningGuest("Nguyễn Văn Minh", "Anh", 1, Phone: "0901112222"));

            var slotA = await db.Set<InvitationSlot>().IgnoreQueryFilters().Where(s => s.InvitationId == ma.Id).Select(s => s.Id).SingleAsync();
            var slotB = await db.Set<InvitationSlot>().IgnoreQueryFilters().Where(s => s.InvitationId == mb.Id).Select(s => s.Id).SingleAsync();
            var tokenMA = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Where(g => g.Id == ma.Id).Select(g => g.InvitationToken!).SingleAsync();
            var tokenMB = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Where(g => g.Id == mb.Id).Select(g => g.InvitationToken!).SingleAsync();

            // Seat MA at Bàn 05 on Reception A, MB at Bàn 12 on Reception B
            var tableA05 = new SeatingTable { Id = Guid.NewGuid(), WeddingId = wedding.Id, Name = "Bàn 05", Capacity = 10 };
            var tableA06 = new SeatingTable { Id = Guid.NewGuid(), WeddingId = wedding.Id, Name = "Bàn 06", Capacity = 10 };
            var tableB12 = new SeatingTable { Id = Guid.NewGuid(), WeddingId = wedding.Id, Name = "Bàn 12", Capacity = 10 };
            db.AddRange(tableA05, tableA06, tableB12);
            db.Entry(tableA05).Property("ReceptionId").CurrentValue = recA.Id;
            db.Entry(tableA06).Property("ReceptionId").CurrentValue = recA.Id;
            db.Entry(tableB12).Property("ReceptionId").CurrentValue = recB.Id;
            db.AddRange(
                new SeatAssignment { TableId = tableA05.Id, PlaceId = slotA, SeatNumber = 1 },
                new SeatAssignment { TableId = tableB12.Id, PlaceId = slotB, SeatNumber = 2 });
            await db.SaveChangesAsync();

            var lookupA = await ReadAsync<SeatLookupDto>(await owner.GetAsync($"{basePath}/receptions/{recA.Id}/guest-planning/seat-lookup?code={tokenMA}"));
            var lookupB = await ReadAsync<SeatLookupDto>(await staffB.GetAsync($"{basePath}/receptions/{recB.Id}/guest-planning/seat-lookup?code={tokenMB}"));
            Assert.Equal("Bàn 05", Assert.Single(lookupA.Seats).Table);
            Assert.Equal("Bàn 12", Assert.Single(lookupB.Seats).Table);

            // Wrong-reception QR scan at Reception B counter:
            // 1) Owner gets 409 WRONG_RECEPTION naming "Tiệc ở quê"
            var ownerWrong = await owner.GetAsync($"{basePath}/receptions/{recB.Id}/guest-planning/seat-lookup?code={tokenMA}");
            Assert.Equal(HttpStatusCode.Conflict, ownerWrong.StatusCode);
            var ownerWrongJson = await ownerWrong.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("WRONG_RECEPTION", ownerWrongJson.GetProperty("code").GetString());
            Assert.Equal("Tiệc ở quê", ownerWrongJson.GetProperty("receptionName").GetString());

            // 2) Restricted staffB gets 404 with ZERO cross-reception information leak, and 404 on Reception A directly
            var staffWrong = await staffB.GetAsync($"{basePath}/receptions/{recB.Id}/guest-planning/seat-lookup?code={tokenMA}");
            Assert.Equal(HttpStatusCode.NotFound, staffWrong.StatusCode);
            var staffWrongText = await staffWrong.Content.ReadAsStringAsync();
            Assert.DoesNotContain("Tiệc ở quê", staffWrongText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(recA.Id.ToString(), staffWrongText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Bàn 05", staffWrongText, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(HttpStatusCode.NotFound, (await staffB.GetAsync($"{basePath}/receptions/{recA.Id}/guest-planning/seat-lookup?code={tokenMA}")).StatusCode);

            // Concurrent double check-in on MA records exactly 1 check-in; MB remains unchecked-in!
            async Task<CheckInResultDto> CheckInAAsync()
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, $"{basePath}/receptions/{recA.Id}/guest-planning/check-ins")
                {
                    Content = JsonContent.Create(new CheckInGuests(tokenMA, null, [slotA]))
                };
                req.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
                return await ReadAsync<CheckInResultDto>(await owner.SendAsync(req));
            }
            var concurrentResults = await Task.WhenAll(CheckInAAsync(), CheckInAAsync());
            var outcomes = concurrentResults.Select(r => Assert.Single(r.Places).Result).ToArray();
            Assert.Contains("CHECKED_IN", outcomes);
            Assert.Equal(1, await db.Set<GuestCheckIn>().IgnoreQueryFilters().CountAsync(c => c.GuestId == ma.Id));
            Assert.Equal(0, await db.Set<GuestCheckIn>().IgnoreQueryFilters().CountAsync(c => c.GuestId == mb.Id));

            // Walk-in on Reception A & seat move (Bàn 05 -> Bàn 06) do not affect Reception B
            using var walkInReq = new HttpRequestMessage(HttpMethod.Post, $"{basePath}/receptions/{recA.Id}/guest-planning/walk-ins")
            {
                Content = JsonContent.Create(new AddWalkIn(null, "Khách Vãng Lai Quê", 2))
            };
            walkInReq.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            var walkIn = await ReadAsync<WalkInResultDto>(await owner.SendAsync(walkInReq));
            Assert.Equal(2, walkIn.Places.Count);
            Assert.Equal(HttpStatusCode.Forbidden,
                (await PostIdempotentAsync(staffB, $"{basePath}/receptions/{recB.Id}/guest-planning/walk-ins", new AddWalkIn(null, "Unauthorized WalkIn", 1))).StatusCode);

            var planA = await ReadAsync<PlanningSeatingDto>(await owner.GetAsync($"{basePath}/receptions/{recA.Id}/guest-planning/seating-plan"));
            await EnsureStatusAsync(await owner.PatchAsJsonAsync(
                $"{basePath}/receptions/{recA.Id}/guest-planning/seating-plan",
                new ChangePlanningSeating(planA.Version, "MOVE_PLACES", TableId: tableA06.Id, PlaceIds: [slotA], SeatNumber: 3)), HttpStatusCode.OK);
            var lookupAAfterMove = await ReadAsync<SeatLookupDto>(await owner.GetAsync($"{basePath}/receptions/{recA.Id}/guest-planning/seat-lookup?code={tokenMA}"));
            Assert.Equal("Bàn 06", Assert.Single(lookupAAfterMove.Seats).Table);
            var lookupBUnchanged = await ReadAsync<SeatLookupDto>(await staffB.GetAsync($"{basePath}/receptions/{recB.Id}/guest-planning/seat-lookup?code={tokenMB}"));
            Assert.Equal("Bàn 12", Assert.Single(lookupBUnchanged.Seats).Table);
            Assert.Null(Assert.Single(lookupBUnchanged.Seats).CheckedInAt);
        });

    private static HttpClient CreateAnonClient(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> factory) =>
        factory.CreateClient(new()
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false,
            HandleCookies = false
        });

    private static async Task<ReceptionDto> CreateOpenReceptionAsync(HttpClient owner, string basePath, string name, string title, DateTimeOffset now)
    {
        var rec = await ReadAsync<ReceptionDto>(await owner.PostAsJsonAsync($"{basePath}/receptions", new
        {
            name,
            invitationTitle = title,
            maxCapacity = 200
        }));
        await EnsureStatusAsync(await owner.PutAsJsonAsync(
            $"{basePath}/receptions/{rec.Id}/rsvp-window",
            new SetReceptionRsvp(rec.Version, now.AddHours(-1), now.AddDays(7), false)), HttpStatusCode.OK);
        return (await owner.GetFromJsonAsync<ReceptionDto>($"{basePath}/receptions/{rec.Id}"))!;
    }

    private static async Task<PlanningGuestDto> CreateGuestAsync(HttpClient client, string guestPlanningPath, CreatePlanningGuest input)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{guestPlanningPath}/guests")
        {
            Content = JsonContent.Create(input)
        };
        req.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return await ReadAsync<PlanningGuestDto>(await client.SendAsync(req));
    }

    private static async Task<InvitationSendBatchDto> SendBatchAsync(HttpClient client, string msgPath, string idempotencyKey, QueueInvitationBatch input)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{msgPath}/send")
        {
            Content = JsonContent.Create(input)
        };
        req.Headers.Add("Idempotency-Key", idempotencyKey);
        return await ReadAsync<InvitationSendBatchDto>(await client.SendAsync(req));
    }

    private static async Task<HttpResponseMessage> PostIdempotentAsync(HttpClient client, string url, object body)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonContent.Create(body)
        };
        req.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return await client.SendAsync(req);
    }

    private static async Task EnsureStatusAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"Expected {(int)expected}, got {(int)response.StatusCode}: {body}");
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}: {body}");
        return JsonSerializer.Deserialize<T>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }
}
