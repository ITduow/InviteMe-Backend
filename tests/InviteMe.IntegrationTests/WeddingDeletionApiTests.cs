using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using InviteMe.Application.Features.Gifts;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Guests.Reception;
using InviteMe.Application.Features.Identity.Accounts;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Seating.Planning;
using InviteMe.Application.Features.Weddings.CoHosts;
using InviteMe.Application.Features.Weddings.Setup;
using InviteMe.Application.Ports.Authentication;
using InviteMe.Domain.Billing;
using InviteMe.Domain.CheckIn;
using InviteMe.Domain.Gifts;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Invitations;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.Seating;
using InviteMe.Domain.Weddings;
using InviteMe.Infrastructure.Persistence;
using InviteMe.Infrastructure.Weddings;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace InviteMe.IntegrationTests;

// DELETE /api/weddings/{id}: the owner confirms, the request is audited, the background purge removes only that wedding.
public sealed class WeddingDeletionApiTests
{
    private const string Password = "Test-only-Pass123!";

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task OwnerConfirmsTheDeletionItIsAuditedAndOnlyThatWeddingIsPurged() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var baseFactory = ReceptionFixture.Api(db);
        // The worker would purge at any moment; the test runs its store calls itself.
        await using var factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            foreach (var worker in services.Where(x => x.ServiceType == typeof(IHostedService) && x.ImplementationType == typeof(WeddingDeletionWorker)).ToArray())
                services.Remove(worker);
        }));
        using var owner = await SignIn(factory, "delete-owner");
        using var other = await SignIn(factory, "delete-other");
        using var guest = Client(factory);
        var ownerId = (await owner.GetFromJsonAsync<AccountDto>("/api/auth/me"))!.Id;
        var removed = await FilledWedding(db, owner, guest, ownerId, "to-delete");
        var kept = await FilledWedding(db, owner, guest, ownerId, "to-keep");
        var keptBefore = await Counts(db, kept);
        Assert.All(keptBefore, x => Assert.True(x.Value > 0, x.Key));
        var version = await db.Weddings.Where(x => x.Id == removed).Select(x => x.Version).SingleAsync();

        // Only the owner, with the exact address, the current version and the package warning accepted.
        var valid = new DeleteWeddingRequest("to-delete", version, true);
        await Problem(HttpStatusCode.Forbidden, "WEDDING_DELETE_OWNER_REQUIRED", await Delete(other, removed, valid));
        await Problem(HttpStatusCode.BadRequest, "WEDDING_DELETE_CONFIRMATION_MISMATCH", await Delete(owner, removed, valid with { ConfirmationSlug = "To-Delete" }));
        await Problem(HttpStatusCode.Conflict, "WEDDING_CONCURRENCY_CONFLICT", await Delete(owner, removed, valid with { ExpectedVersion = version + 1 }));
        Assert.Equal(HttpStatusCode.BadRequest, (await Delete(owner, removed, valid with { AcknowledgePackageLoss = false })).StatusCode);
        await Problem(HttpStatusCode.NotFound, "WEDDING_NOT_FOUND", await Delete(owner, Guid.NewGuid(), valid));
        Assert.Equal("DRAFT", await db.Weddings.Where(x => x.Id == removed).Select(x => x.Status).SingleAsync());

        // Accepted once; asking again changes nothing.
        foreach (var _ in new[] { 1, 2 })
        {
            var accepted = await Delete(owner, removed, valid);
            Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
            var body = (await accepted.Content.ReadFromJsonAsync<WeddingDeletionAccepted>())!;
            Assert.Equal((removed, "DELETION_PENDING"), (body.WeddingId, body.Status));
            Assert.NotEqual(default, body.RequestedAt);
        }
        Assert.Equal("ARCHIVED", await db.Weddings.Where(x => x.Id == removed).Select(x => x.Status).SingleAsync());
        Assert.False(await db.Subscriptions.AnyAsync(x => x.WeddingId == removed && x.Status == Subscription.Active));
        var request = await db.AuditLogs.AsNoTracking().SingleAsync(x => x.Action == "WEDDING_DELETION_REQUESTED");
        Assert.Equal((removed, "USER", ownerId, "weddings", removed),
            (request.WeddingId!.Value, request.ActorType, request.ActorUserId!.Value, request.EntityType, request.EntityId!.Value));

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWeddingDeletionStore>();
            Assert.Equal(removed, Assert.Single(await store.PendingAsync(10, default)));
            await store.PurgeAsync(kept, default); // not requested: must not delete anything
            await store.PurgeAsync(removed, default);
        }
        Assert.Equal(kept, (await db.Weddings.AsNoTracking().SingleAsync()).Id);
        Assert.All(await Counts(db, removed), x => Assert.True(x.Value == 0, $"{x.Key} still has {x.Value} rows"));
        Assert.Equal(keptBefore, await Counts(db, kept));

        // The history survives without the wedding and without contact data or tokens.
        var deleted = await db.AuditLogs.AsNoTracking().SingleAsync(x => x.Action == "WEDDING_DELETED");
        Assert.Equal((ownerId, "weddings", removed), (deleted.ActorUserId!.Value, deleted.EntityType, deleted.EntityId!.Value));
        var all = await db.AuditLogs.AsNoTracking().ToListAsync();
        Assert.Null(all.Single(x => x.Action == "WEDDING_DELETION_REQUESTED").WeddingId);
        var metadata = System.Text.RegularExpressions.Regex.Unescape(string.Join('\n', all.Select(x => x.Metadata)));
        foreach (var secret in new[] { "0901234567", "helper@example.test", "0000000001", "Chúc hai bạn" })
            Assert.DoesNotContain(secret, metadata);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task DeletionIsBlockedWhileDeliveryIsInProgressOrPlanOrderNeedsPaymentReview() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!);
        using var owner = await CoHostPermissionTests.SignIn(factory, "delete-guard-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "delete-guards");
        var now = DateTimeOffset.UtcNow;

        var guest = (await PlanningTestData.Guests(db, wedding.Id, "PENDING", "Khách Đang Gửi"))[0];
        var batch = new InvitationSendBatch
        {
            Id = Guid.NewGuid(), WeddingId = wedding.Id, RequestedBy = wedding.OwnerUserId,
            IdempotencyKey = Guid.NewGuid().ToString(), RequestHash = "guard", Subject = "Thiệp",
            ContentTemplate = "Nội dung", Channels = "EMAIL", CreatedAt = now
        };
        var job = new InvitationSendJob
        {
            Id = Guid.NewGuid(), BatchId = batch.Id, WeddingId = wedding.Id, ReceptionInvitationId = guest.Id,
            Channel = "EMAIL", Recipient = "g@example.test", Subject = "Thiệp", Content = "c", RsvpLink = "r", QrLink = "q",
            Status = "SENDING", AttemptCount = 1, NextAttemptAt = now, LeaseId = Guid.NewGuid(), LeaseUntil = now.AddMinutes(5), CreatedAt = now
        };
        db.InvitationSendBatches.Add(batch);
        db.InvitationSendJobs.Add(job);
        await db.SaveChangesAsync();

        var valid = new DeleteWeddingRequest(wedding.Slug, wedding.Version, true);
        await Problem(HttpStatusCode.Conflict, "WEDDING_DELIVERY_IN_PROGRESS", await Delete(owner, wedding.Id, valid));

        job.Status = "SENT";
        var basic = await db.Plans.SingleAsync(p => p.Code == Plan.Basic);
        var underpaid = PlanOrder.Create(wedding.Id, wedding.OwnerUserId, basic.Id, "IMGUARD01", 200_000, now);
        underpaid.AddPayment(50_000, now);
        db.Add(underpaid);
        await db.SaveChangesAsync();

        await Problem(HttpStatusCode.Conflict, "WEDDING_PLAN_PAYMENT_REVIEW_REQUIRED", await Delete(owner, wedding.Id, valid));
    });

    // Guests, an answer, a table, a check-in, a gift and a pending co-host invitation.
    private static async Task<Guid> FilledWedding(InviteMeDbContext db, HttpClient owner, HttpClient guest, Guid ownerId, string slug)
    {
        var wedding = Wedding.Create(ownerId, "Tuấn & Hạnh", slug, 100);
        db.Weddings.Add(wedding);
        await db.SaveChangesAsync();
        await PlanApiTests.UseBasicPlan(db, wedding.Id);
        var root = $"/api/weddings/{wedding.Id}";
        await using var scoped = await ReceptionFixture.ForWedding(db, wedding.Id);
        var planning = $"{root}/receptions/{scoped.CurrentReceptionId}/guest-planning";
        using var import = new HttpRequestMessage(HttpMethod.Post, planning + "/imports")
        {
            Content = JsonContent.Create(new PlanningImport([new PlanningRow(2, "An", Phone: "0901234567").Named(2), new(3, "Bình")]))
        };
        import.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        await Ok(await owner.SendCheckedImportAsync(import));
        var an = await scoped.Set<ReceptionInvitation>().AsNoTracking().SingleAsync(x => x.WeddingId == wedding.Id && x.Members.Any(m => m.FullName.StartsWith("An")));
        await Ok(await guest.PostAsJsonAsync($"/api/rsvp/{an.InvitationToken}", new SubmitRsvp(0, "ATTENDING", 2, "Không ăn cay")));
        var plan = (await (await Ok(await owner.PatchAsJsonAsync(planning + "/seating-plan",
            new ChangePlanningSeating(0, "CREATE_TABLE", Name: "Bàn 1", Capacity: 10)))).Content.ReadFromJsonAsync<PlanningSeatingDto>())!;
        var place = plan.Places.First(x => x.ReceptionInvitationId == an.Id).Id;
        await Ok(await owner.PatchAsJsonAsync(planning + "/seating-plan",
            new ChangePlanningSeating(plan.Version, "MOVE_PLACES", plan.Tables.Single().Id, GuestIds: [place])));
        await Ok(await owner.PostAsJsonAsync(planning + "/check-ins", new CheckInGuests(an.InvitationToken, null, [place])));
        await Ok(await owner.PostAsJsonAsync(root + "/gifts/accounts", new SaveGiftAccount("970422", "0000000001", "Nguyễn Văn A", "Nhà trai")));
        using var gift = new HttpRequestMessage(HttpMethod.Post, "/api/gifts/" + an.InvitationToken)
        {
            Content = JsonContent.Create(new CreateGuestGift(500_000, "Chúc hai bạn"))
        };
        gift.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        await Ok(await guest.SendAsync(gift));
        await Ok(await owner.PostAsJsonAsync(root + "/co-host-invitations",
            new CreateCoHostInvitationInput("helper@example.test", [new("GUEST_VIEW", [], true)])));
        return wedding.Id;
    }

    private static async Task<SortedDictionary<string, int>> Counts(InviteMeDbContext db, Guid wedding) => new()
    {
        ["guests"] = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().CountAsync(x => x.WeddingId == wedding),
        ["places"] = await db.Set<Guest>().CountAsync(x => db.Set<ReceptionInvitation>().IgnoreQueryFilters().Any(g => g.Id == x.ReceptionInvitationId && g.WeddingId == wedding)),
        ["rsvps"] = await db.Set<RsvpResponse>().IgnoreQueryFilters().CountAsync(x => x.WeddingId == wedding),
        ["history"] = await db.Set<RsvpResponseHistory>().CountAsync(x => db.Set<RsvpResponse>().IgnoreQueryFilters().Any(r => r.Id == x.RsvpId && r.WeddingId == wedding)),
        ["tables"] = await db.Set<SeatingTable>().IgnoreQueryFilters().CountAsync(x => x.WeddingId == wedding),
        ["seats"] = await db.Set<SeatAssignment>().CountAsync(x => db.Set<SeatingTable>().IgnoreQueryFilters().Any(t => t.Id == x.TableId && t.WeddingId == wedding)),
        ["check-ins"] = await db.Set<GuestCheckIn>().IgnoreQueryFilters().CountAsync(x => db.Set<Guest>().Any(p => p.Id == x.GuestId &&
            db.Set<ReceptionInvitation>().IgnoreQueryFilters().Any(g => g.Id == p.ReceptionInvitationId && g.WeddingId == wedding))),
        ["gift accounts"] = await db.Set<GiftBankAccount>().CountAsync(x => x.WeddingId == wedding),
        ["gifts"] = await db.Set<Gift>().CountAsync(x => x.WeddingId == wedding),
        ["co-host invitations"] = await db.CoHostInvitations.CountAsync(x => x.WeddingId == wedding),
        ["subscriptions"] = await db.Subscriptions.CountAsync(x => x.WeddingId == wedding)
    };

    private static Task<HttpResponseMessage> Delete(HttpClient client, Guid wedding, DeleteWeddingRequest body) =>
        client.SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/api/weddings/{wedding}") { Content = JsonContent.Create(body) });

    private static async Task Problem(HttpStatusCode status, string code, HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == status, $"expected {(int)status} but got {(int)response.StatusCode}: {body}");
        Assert.Equal(code, JsonDocument.Parse(body).RootElement.GetProperty("code").GetString());
    }

    private static async Task<HttpResponseMessage> Ok(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"{response.RequestMessage?.RequestUri}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return response;
    }

    private static HttpClient Client(WebApplicationFactory<Program> factory) =>
        factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });

    private static async Task<HttpClient> SignIn(WebApplicationFactory<Program> factory, string prefix)
    {
        var client = Client(factory);
        var email = $"{prefix}-{Guid.NewGuid():N}@example.test";
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/auth/register", new RegisterAccount(email, Password, prefix))).StatusCode);
        var login = await client.PostAsJsonAsync("/api/auth/login", new LoginAccount(email, Password));
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString());
        return client;
    }
}
