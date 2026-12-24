using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using InviteMe.Application.Features.Billing;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Guests.Reception;
using InviteMe.Application.Features.Invitations;
using InviteMe.Application.Features.Invitations.Messaging;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Seating.Planning;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Domain.AI;
using InviteMe.Domain.Billing;
using InviteMe.Domain.Gifts;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Invitations;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.Weddings;
using InviteMe.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace InviteMe.IntegrationTests;

public sealed class ReceptionDeletionTests
{
    private static WebApplicationFactory<Program> Factory(DatabaseApiFactory baseline, IReceptionLifecyclePublisher? publisher = null) =>
        baseline.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            foreach (var worker in services.Where(s => s.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService) &&
                s.ImplementationType?.Name is "InvitationDeliveryWorker" or "ThankYouDeliveryWorker" or "RsvpReminderWorker" or "ReceptionDeletionWorker" or "WeddingDeletionWorker").ToArray()) services.Remove(worker);
            services.RemoveAll<IInvitationChannelSender>(); services.AddSingleton<IInvitationChannelSender, NoTransport>();
            if (publisher is not null) { services.RemoveAll<IReceptionLifecyclePublisher>(); services.AddSingleton(publisher); }
        }));
    private static Dictionary<string, string?> Configuration(bool enabled = true) => new()
    { ["MultiReception:Enabled"] = "true", ["MultiReception:DeletionEnabled"] = enabled.ToString(), ["MultiReception:DeletionCompatibilityValidated"] = enabled.ToString() };
    private static async Task<T> Read<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }
    private static string Root(Guid w, Guid r) => $"/api/weddings/{w}/receptions/{r}";
    private static async Task<ReceptionDto> Reception(HttpClient owner, Guid w, string type) => await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{w}/receptions", new { name = InviteMe.Domain.Weddings.LegacyReceptionLabel.Resolve(type) }));
    // Deletion fixtures record attendance as a host: explicitly open and lock the reception first.
    private static async Task RecordAttendance(HttpClient owner, Guid weddingId, Guid receptionId, Guid invitationId)
    {
        var root = Root(weddingId, receptionId);
        var rec = await Read<ReceptionDto>(await owner.GetAsync(root));
        await Read<ReceptionDto>(await owner.PutAsJsonAsync(root + "/rsvp-window", new SetReceptionRsvp(rec.Version,
            rec.RsvpOpensAt ?? DateTimeOffset.UtcNow.AddMinutes(-1), rec.RsvpDeadline, true)));
        await Read<RsvpDto>(await owner.PutAsJsonAsync(root + $"/rsvps/{invitationId}", new SubmitRsvp(0, "ATTENDING", 1)));
    }
    private static async Task<HttpResponseMessage> Submit(HttpClient owner, Guid w, Guid r, ReceptionDeletionImpact impact, string key)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Root(w, r) + "/deletions")
        { Content = JsonContent.Create(new DeleteReception(impact.ReceptionVersion, impact.PreviewHash, impact.ReceptionType, true)) };
        request.Headers.Add("Idempotency-Key", key); return await owner.SendAsync(request);
    }
    private static async Task<ReceptionDeletionStatus> Delete(HttpClient owner, Guid w, Guid r, string key)
    {
        var preview = await Read<ReceptionDeletionImpact>(await owner.GetAsync(Root(w, r) + "/deletion-preview"));
        return await Read<ReceptionDeletionStatus>(await Submit(owner, w, r, preview, key));
    }
    private static async Task Pump(WebApplicationFactory<Program> factory, Guid id)
    { await using var scope = factory.Services.CreateAsyncScope(); await scope.ServiceProvider.GetRequiredService<IReceptionDeletionStore>().ProcessAsync(id, default); }
    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task GateAuthorizationStaleImpactAndLastReceptionAreSafe() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var disabledBase = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration: Configuration(false));
        await using var disabled = Factory(disabledBase);
        using var owner = await CoHostPermissionTests.SignIn(disabled, "deletion-gate-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "deletion-gate");
        var reception = await Reception(owner, wedding.Id, "GROOM");
        var preview = await Read<ReceptionDeletionImpact>(await owner.GetAsync(Root(wedding.Id, reception.Id) + "/deletion-preview"));
        Assert.False(preview.AdmissionEnabled);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Submit(owner, wedding.Id, reception.Id, preview, "gate-key")).StatusCode);
        Assert.Empty(await db.Set<ReceptionDeletionOperation>().ToListAsync());
        Assert.Equal(WeddingReceptionStatus.ACTIVE, (await db.Set<WeddingReception>().AsNoTracking().SingleAsync()).Status);
        await using var enabledBase = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration: Configuration());
        await using var enabled = Factory(enabledBase);
        using var activeOwner = enabled.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        activeOwner.DefaultRequestHeaders.Authorization = owner.DefaultRequestHeaders.Authorization;
        using var outsider = await CoHostPermissionTests.SignIn(enabled, "deletion-outsider");
        Assert.Equal(HttpStatusCode.Forbidden, (await outsider.GetAsync(Root(wedding.Id, reception.Id) + "/deletion-preview")).StatusCode);
        using var cohost = await CoHostPermissionTests.SignIn(enabled, "deletion-cohost");
        await CoHostPermissionTests.AddCoHostAsync(activeOwner, cohost, wedding.Id);
        Assert.Equal(HttpStatusCode.Forbidden, (await cohost.GetAsync(Root(wedding.Id, reception.Id) + "/deletion-preview")).StatusCode);
        await Guest(activeOwner, wedding.Id, reception.Id, "Changed after preview");
        Assert.Equal(HttpStatusCode.Conflict, (await Submit(activeOwner, wedding.Id, reception.Id, preview, "stale-key")).StatusCode);
        var fresh = await Read<ReceptionDeletionImpact>(await activeOwner.GetAsync(Root(wedding.Id, reception.Id) + "/deletion-preview"));
        using (var forged = new HttpRequestMessage(HttpMethod.Post, Root(wedding.Id, reception.Id) + "/deletions") { Content = JsonContent.Create(new DeleteReception(fresh.ReceptionVersion, fresh.PreviewHash, "GROOM", false)) })
        { forged.Headers.Add("Idempotency-Key", "forged"); Assert.Equal(HttpStatusCode.BadRequest, (await activeOwner.SendAsync(forged)).StatusCode); }
        var accepted = await Read<ReceptionDeletionStatus>(await Submit(activeOwner, wedding.Id, reception.Id, fresh, "accepted-key"));
        Assert.Equal(HttpStatusCode.Forbidden, (await outsider.GetAsync($"/api/weddings/{wedding.Id}/receptions/deletion-operations/{accepted.Id}")).StatusCode);
        // Gate disablement cannot abandon an already accepted, safely resumable operation.
        await Pump(disabled, accepted.Id);
        Assert.Equal("COMPLETED", (await Read<ReceptionDeletionStatus>(await activeOwner.GetAsync($"/api/weddings/{wedding.Id}/receptions/deletion-operations/{accepted.Id}"))).Stage);
        Assert.Empty(await db.Set<WeddingReception>().ToListAsync()); Assert.True(await db.Weddings.AnyAsync(w => w.Id == wedding.Id));
        var empty = await Reception(activeOwner, wedding.Id, "JOINT");
        var emptyOperation = await Delete(activeOwner, wedding.Id, empty.Id, "empty-key"); await Pump(enabled, emptyOperation.Id);
        Assert.Empty(await db.Set<WeddingReception>().ToListAsync());
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task WholeWeddingDeletionStillPurgesReceptionRootsWithoutAffectingAnotherWedding() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var baseline = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration: Configuration());
        await using var factory = Factory(baseline);
        using var owner = await CoHostPermissionTests.SignIn(factory, "whole-wedding-owner");
        var w = await CoHostPermissionTests.CreateWedding(db, owner, "whole-wedding");
        var other = await CoHostPermissionTests.CreateWedding(db, owner, "retained-wedding");
        var a = await Reception(owner, w.Id, "GROOM"); var b = await Reception(owner, w.Id, "BRIDE");
        var keep = await Reception(owner, other.Id, "JOINT");
        var guest = await Guest(owner, w.Id, a.Id, "Whole target");
        await Guest(owner, w.Id, b.Id, "Bride target"); await Guest(owner, other.Id, keep.Id, "Retained other");
        await RecordAttendance(owner, w.Id, a.Id, guest.Id);
        // Include completed deletion evidence as well as live Reception roots.
        var deletion = await Delete(owner, w.Id, b.Id, "whole-child"); await Pump(factory, deletion.Id);
        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<InviteMe.Application.Features.Weddings.Setup.IWeddingDeletionStore>();
        var current = await db.Weddings.AsNoTracking().SingleAsync(x => x.Id == w.Id);
        await store.RequestAsync(w.Id, w.OwnerUserId, new(current.Slug, current.Version, true), default);
        await store.PurgeAsync(w.Id, default);
        Assert.False(await db.Weddings.AnyAsync(x => x.Id == w.Id));
        Assert.False(await db.Set<WeddingReception>().AnyAsync(x => x.WeddingId == w.Id));
        Assert.False(await db.Set<ReceptionDeletionOperation>().AnyAsync(x => x.WeddingId == w.Id));
        Assert.Single(await db.Set<ReceptionInvitation>().IgnoreQueryFilters().ToListAsync());
        Assert.True(await db.Weddings.AnyAsync(x => x.Id == other.Id));
        Assert.True(await db.Set<WeddingReception>().AnyAsync(x => x.Id == keep.Id));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task ConcurrentPreviewConfirmationAndGuestCreationCannotInvalidateAcknowledgedImpact() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var baseline = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration: Configuration());
        await using var factory = Factory(baseline);
        using var owner = await CoHostPermissionTests.SignIn(factory, "delete-race-owner");
        var w = await CoHostPermissionTests.CreateWedding(db, owner, "delete-race"); var r = await Reception(owner, w.Id, "GROOM");
        var preview = await Read<ReceptionDeletionImpact>(await owner.GetAsync(Root(w.Id, r.Id) + "/deletion-preview"));
        using var create = new HttpRequestMessage(HttpMethod.Post, Root(w.Id, r.Id) + "/guest-planning/guests")
        { Content = JsonContent.Create(new CreatePlanningGuest("Concurrent guest")) };
        create.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var submitTask = Submit(owner, w.Id, r.Id, preview, "race-delete"); var guestTask = owner.SendAsync(create);
        await Task.WhenAll(submitTask, guestTask);
        using var submitted = await submitTask; using var created = await guestTask;
        if (submitted.IsSuccessStatusCode)
        {
            Assert.Contains(created.StatusCode, new[] { HttpStatusCode.NotFound, HttpStatusCode.Conflict });
            var code = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString();
            Assert.Contains(code, new[] { "RECEPTION_UNAVAILABLE", "RECEPTION_DELETING" });
            Assert.False(await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AnyAsync(g => g.WeddingId == w.Id));
            var accepted = await Read<ReceptionDeletionStatus>(submitted); await Task.WhenAll(Pump(factory, accepted.Id), Pump(factory, accepted.Id));
            Assert.Equal("COMPLETED", (await Read<ReceptionDeletionStatus>(await owner.GetAsync(Root(w.Id, r.Id) + "/deletion-operation"))).Stage);
        }
        else
        {
            Assert.Equal(HttpStatusCode.Conflict, submitted.StatusCode); Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            Assert.Equal(WeddingReceptionStatus.ACTIVE, (await db.Set<WeddingReception>().AsNoTracking().SingleAsync()).Status);
        }
        Assert.True(await db.Weddings.AnyAsync(x => x.Id == w.Id));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task OldUntrackedDispatchRequiresProofAndLateWorkerResultsPersistAfterPurge() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var baseline = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration: Configuration()); await using var factory = Factory(baseline);
        using var owner = await CoHostPermissionTests.SignIn(factory, "old-worker-owner"); var w = await CoHostPermissionTests.CreateWedding(db, owner, "old-worker");
        var r = await Reception(owner, w.Id, "GROOM"); var guest = await Guest(owner, w.Id, r.Id, "Old worker recipient");
        var now = DateTimeOffset.UtcNow; var lease = Guid.NewGuid();
        var batch = new InvitationSendBatch { Id = Guid.NewGuid(), WeddingId = w.Id, RequestedBy = w.OwnerUserId, IdempotencyKey = "old-worker", RequestHash = new string('a', 64), Channels = "EMAIL", CreatedAt = now };
        db.Add(batch); db.Entry(batch).Property("ReceptionId").CurrentValue = r.Id;
        var job = new InvitationSendJob { Id = Guid.NewGuid(), BatchId = batch.Id, WeddingId = w.Id, ReceptionInvitationId = guest.Id, Channel = "EMAIL", Recipient = "old-worker@example.test", Content = "Immutable", Status = "SENDING", ProviderName = "SMTP", LeaseId = lease, LeaseUntil = now.AddMinutes(-10), CreatedAt = now, NextAttemptAt = now };
        db.Add(job); db.Entry(job).Property("ReceptionId").CurrentValue = r.Id; await db.SaveChangesAsync();
        var op = await Delete(owner, w.Id, r.Id, "old-worker-delete"); await Pump(factory, op.Id);
        var status = await Read<ReceptionDeletionStatus>(await owner.GetAsync(Root(w.Id, r.Id) + "/deletion-operation"));
        Assert.Equal("NEEDS_REVIEW", status.Stage); Assert.Null(status.CompletedAt);
        var dispatch = Assert.Single(status.Dispatches!); Assert.NotNull(dispatch.AdmittedAt);
        var proof = new ResolveReceptionDispatch(job.Id, "INVITATION", dispatch.AttemptId, "ACCEPTED", "synthetic-smtp-log", true, "old-message");
        await Read<ReceptionDeletionStatus>(await owner.PostAsJsonAsync($"/api/weddings/{w.Id}/receptions/deletion-operations/{op.Id}/reconcile", proof)); await Pump(factory, op.Id);
        Assert.False(await db.InvitationSendJobs.IgnoreQueryFilters().AnyAsync(j => j.Id == job.Id));
        await using var scope = factory.Services.CreateAsyncScope(); var worker = scope.ServiceProvider.GetRequiredService<IInvitationMessagingStore>();
        Assert.Equal("ACCEPTED", (await db.Set<InvitationDeliveryConsumption>().AsNoTracking().SingleAsync()).ProviderStatus);
        await worker.MarkSentAsync(job.Id, lease, "old-message", default);
        Assert.Equal("SENT", (await db.Set<InvitationDeliveryConsumption>().AsNoTracking().SingleAsync()).ProviderStatus);
        Assert.Equal("SENT", (await db.Set<ReceptionDispatchReceipt>().AsNoTracking().SingleAsync()).Status);
        await worker.MarkFailedAsync(job.Id, lease, "DELIVERY_UNEXPECTED_ERROR", true, default);
        Assert.Equal("SENT", (await db.Set<InvitationDeliveryConsumption>().AsNoTracking().SingleAsync()).ProviderStatus);
        Assert.False(await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AnyAsync(g => g.Id == guest.Id));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task DeletionSerializesImportRestoreRsvpApprovalCheckInPublishSendAndSeatingWriters() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var baseline = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration: Configuration()); await using var factory = Factory(baseline);
        using var owner = await CoHostPermissionTests.SignIn(factory, "writers-race-owner"); var w = await CoHostPermissionTests.CreateWedding(db, owner, "writers-race");
        foreach (var mode in new[] { "IMPORT", "RESTORE", "RSVP", "APPROVE", "CHECK_IN", "PUBLISH", "SEND", "SEATING" })
        {
            var r = await Reception(owner, w.Id, "GROOM"); var root = Root(w.Id, r.Id);
            var guest = await Guest(owner, w.Id, r.Id, "Target " + mode);
            PlanningGuestDto? archivedFixture = null;
            ArchivePlanningGuestResult? archivedResult = null;
            if (mode == "RESTORE")
            {
                archivedFixture = await Guest(owner, w.Id, r.Id, "Archived recipient");
                archivedResult = await Read<ArchivePlanningGuestResult>(await owner.DeleteAsync(root + $"/guest-planning/guests/{archivedFixture.Id}?expectedVersion={archivedFixture.Version}"));
            }
            await RecordAttendance(owner, w.Id, r.Id, guest.Id);
            var place = await db.Set<Guest>().Where(p => p.ReceptionInvitationId == guest.Id).OrderBy(p => p.InvitationOrder).Select(p => p.Id).FirstAsync();
            HttpRequestMessage change;
            if (mode == "IMPORT")
            {
                var input = new PlanningImport([new(1, "Imported " + mode, null, 1, "GROOM")]);
                var checkedInput = await Read<PlanningImportPreview>(await owner.PostAsJsonAsync(root + "/guest-planning/imports/check", input));
                Assert.Empty(checkedInput.Errors);
                change = new(HttpMethod.Post, root + "/guest-planning/imports") { Content = JsonContent.Create(input with { PreviewToken = checkedInput.PreviewToken, Decisions = [new(1, "CREATE_SEPARATE")] }) };
            }
            else if (mode == "RESTORE")
            {
                change = new(HttpMethod.Post, root + $"/guest-planning/guests/{archivedFixture!.Id}/restore?expectedVersion={archivedResult!.Version}");
            }
            else if (mode == "RSVP") change = new(HttpMethod.Put, root + $"/rsvps/{guest.Id}") { Content = JsonContent.Create(new SubmitRsvp(1, "DECLINED", 0)) };
            else if (mode == "APPROVE")
            {
                var request = RsvpChangeRequest.Create(w.Id, guest.Id, JsonSerializer.Serialize(new SubmitRsvp(1, "DECLINED", 0), new JsonSerializerOptions(JsonSerializerDefaults.Web)), RsvpChangeRequest.LockedReason, DateTimeOffset.UtcNow);
                db.Add(request); db.Entry(request).Property("ReceptionId").CurrentValue = r.Id; await db.SaveChangesAsync();
                change = new(HttpMethod.Post, root + $"/rsvps/requests/{request.Id}/approve");
            }
            else if (mode == "CHECK_IN") change = new(HttpMethod.Post, root + "/guest-planning/check-ins") { Content = JsonContent.Create(new CheckInGuests(null, guest.Id, [place])) };
            else if (mode == "SEATING") change = new(HttpMethod.Patch, root + "/guest-planning/seating-plan") { Content = JsonContent.Create(new ChangePlanningSeating(0, "CREATE_TABLE", Name: "Concurrent table", Capacity: 10)) };
            else
            {
                var draft = await Read<InvitationDesignDto>(await owner.PutAsJsonAsync(root + "/invitation-design", new SaveInvitationDesign(0, PublicationLifecycleTests.Design("Race card"))));
                if (mode == "PUBLISH") change = new(HttpMethod.Post, root + "/invitation-design/publish") { Content = JsonContent.Create(new PublishInvitationDesign(draft.Version, 0)) };
                else
                {
                    await Read<InvitationDesignDto>(await owner.PostAsJsonAsync(root + "/invitation-design/publish", new PublishInvitationDesign(draft.Version, 0)));
                    await Read<InvitationDraftDto>(await owner.PutAsJsonAsync(root + "/invitation-messages/draft", new SaveInvitationDraft("Immutable send", InvitationMessageTemplate.Default(), 0)));
                    change = new(HttpMethod.Post, root + "/invitation-messages/send") { Content = JsonContent.Create(new QueueInvitationBatch([guest.Id], null, ["EMAIL"])) };
                }
            }
            using (change)
            {
                change.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
                var preview = await Read<ReceptionDeletionImpact>(await owner.GetAsync(root + "/deletion-preview"));
                var deleting = Submit(owner, w.Id, r.Id, preview, "race-" + mode); var writing = owner.SendAsync(change);
                await Task.WhenAll(deleting, writing); using var deletion = await deleting; using var write = await writing;
                Guid op;
                if (deletion.IsSuccessStatusCode)
                {
                    Assert.True(write.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Conflict, mode + ": " + await write.Content.ReadAsStringAsync());
                    op = (await Read<ReceptionDeletionStatus>(deletion)).Id;
                }
                else
                {
                    Assert.Equal(HttpStatusCode.Conflict, deletion.StatusCode);
                    Assert.True(write.IsSuccessStatusCode, mode + ": " + await write.Content.ReadAsStringAsync());
                    op = (await Delete(owner, w.Id, r.Id, "reviewed-" + mode)).Id;
                }
                await Pump(factory, op);
                Assert.Equal("COMPLETED", (await Read<ReceptionDeletionStatus>(await owner.GetAsync(root + "/deletion-operation"))).Stage);
                Assert.False(await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AnyAsync(g => EF.Property<Guid?>(g, "ReceptionId") == r.Id));
                Assert.True(await db.Weddings.AnyAsync(x => x.Id == w.Id));
            }
        }
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task CrossReceptionHistoryAnomalyStopsPurgeAndHistoryUpdatesRemainForbidden() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var baseline = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration: Configuration()); await using var factory = Factory(baseline);
        using var owner = await CoHostPermissionTests.SignIn(factory, "anomaly-owner"); var w = await CoHostPermissionTests.CreateWedding(db, owner, "anomaly");
        var a = await Reception(owner, w.Id, "GROOM"); var b = await Reception(owner, w.Id, "BRIDE");
        var ga = await Guest(owner, w.Id, a.Id, "Target anomaly"); var gb = await Guest(owner, w.Id, b.Id, "Other anomaly");
        await RecordAttendance(owner, w.Id, a.Id, ga.Id);
        var answer = await db.Set<RsvpResponse>().IgnoreQueryFilters().SingleAsync(x => x.GuestId == ga.Id);
        var anomaly = RsvpResponseHistory.Record(answer.Id, "ATTENDING", 1, "ATTENDING", 1, "{}", "{}", null, gb.Id, "Synthetic cross-reference", DateTimeOffset.UtcNow);
        db.Add(anomaly); await db.SaveChangesAsync();
        var op = await Delete(owner, w.Id, a.Id, "anomaly-delete"); await Pump(factory, op.Id);
        var status = await Read<ReceptionDeletionStatus>(await owner.GetAsync(Root(w.Id, a.Id) + "/deletion-operation"));
        Assert.Equal("NEEDS_REVIEW", status.Stage); Assert.Equal("RECEPTION_REFERENCE_CONFLICT", status.ErrorCode); Assert.Null(status.CompletedAt);
        Assert.Equal(2, await db.Set<ReceptionInvitation>().IgnoreQueryFilters().CountAsync()); Assert.Equal(2, await db.Set<RsvpResponseHistory>().CountAsync());
        Assert.Empty(await db.Set<RevokedInvitationToken>().ToListAsync());
        await using var guard = await db.Database.BeginTransactionAsync();
        await Assert.ThrowsAnyAsync<Exception>(() => db.Database.ExecuteSqlInterpolatedAsync($"UPDATE inviteme.rsvp_response_history SET reason='forged' WHERE id={anomaly.Id}"));
        await guard.RollbackAsync();
    });

    private sealed class MutableClock : TimeProvider
    { public DateTimeOffset Now = DateTimeOffset.UtcNow; public override DateTimeOffset GetUtcNow() => Now; }

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task StoryExpiryKeepsSharedSetupAnchorInclusiveBoundaryAndGuestInvitationIndependence() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync(); var clock = new MutableClock();
        await using var baseline = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration: Configuration());
        await using var factory = Factory(baseline).WithWebHostBuilder(builder => builder.ConfigureTestServices(services => { services.RemoveAll<TimeProvider>(); services.AddSingleton<TimeProvider>(clock); }));
        using var owner = await CoHostPermissionTests.SignIn(factory, "expiry-anchor-owner"); var w = await CoHostPermissionTests.CreateWedding(db, owner, "expiry-anchor");
        var boundary = new DateTimeOffset(2027, 1, 1, 12, 0, 0, TimeSpan.Zero); var anchor = boundary.AddDays(-7);
        var settings = WeddingSettings.Create(w.Id); settings.SetMainEvent(anchor, "Shared anchor", "Shared address"); settings.SaveWebsiteDraft(PublicationLifecycleTests.WebsiteDesign("Shared story").GetRawText()); settings.PublishWebsite(); db.Add(settings);
        var plan = await db.Plans.SingleAsync(x => x.Code == Plan.Free); db.Add(Subscription.ForWedding(w.OwnerUserId, plan.Id, w.Id, DateTimeOffset.UtcNow));
        db.Add(WeddingEvent.Create(w.Id, "Later Story event", null, boundary.AddMonths(9), null, "UTC", null, null, null, 0)); await db.SaveChangesAsync();
        var r = await Reception(owner, w.Id, "GROOM");
        var receptionStart = boundary.AddMonths(6);
        var receptionBoundary = receptionStart.AddDays(7);
        await Read<ReceptionDto>(await owner.PutAsJsonAsync(Root(w.Id, r.Id), new UpdateReception(r.Version, r.Name, receptionStart, null, "UTC", "Independent reception", null, null, 50)));
        var guest = await Guest(owner, w.Id, r.Id, "Expiry recipient"); var token = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Where(g => g.Id == guest.Id).Select(g => g.InvitationToken).SingleAsync();
        var design = await Read<InvitationDesignDto>(await owner.PutAsJsonAsync(Root(w.Id, r.Id) + "/invitation-design", new SaveInvitationDesign(0, PublicationLifecycleTests.Design("Guest card"))));
        await Read<InvitationDesignDto>(await owner.PostAsJsonAsync(Root(w.Id, r.Id) + "/invitation-design/publish", new PublishInvitationDesign(design.Version, 0)));
        using var anonymous = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        // Active reception extends the public link anchor past MainEventAt, while WeddingEvent stays ignored.
        clock.Now = receptionBoundary;
        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync("/api/public/weddings/expiry-anchor")).StatusCode);
        clock.Now = receptionBoundary.AddTicks(1);
        Assert.Equal(HttpStatusCode.Gone, (await anonymous.GetAsync("/api/public/weddings/expiry-anchor")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync($"/api/guest-invitations/{token}")).StatusCode);
        var before = JsonSerializer.Serialize(await db.WeddingSettings.AsNoTracking().SingleAsync(x => x.WeddingId == w.Id));
        var op = await Delete(owner, w.Id, r.Id, "expiry-reception"); await Pump(factory, op.Id);
        Assert.Equal(before, JsonSerializer.Serialize(await db.WeddingSettings.AsNoTracking().SingleAsync(x => x.WeddingId == w.Id)));
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync($"/api/guest-invitations/{token}")).StatusCode);
        // Once the reception is deleted, MainEventAt remains the anchor (still ignoring WeddingEvent).
        clock.Now = boundary;
        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync("/api/public/weddings/expiry-anchor")).StatusCode);
        clock.Now = boundary.AddTicks(1);
        Assert.Equal(HttpStatusCode.Gone, (await anonymous.GetAsync("/api/public/weddings/expiry-anchor")).StatusCode);
        // Clearing MainEventAt on an already-published FREE wedding falls back to first publish / Wedding.CreatedAt.
        settings.SetMainEvent(null, "Shared anchor", "Shared address"); await db.SaveChangesAsync();
        var createdAt = await db.Weddings.AsNoTracking().Where(x => x.Id == w.Id).Select(x => x.CreatedAt).SingleAsync();
        clock.Now = createdAt.AddDays(7);
        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync("/api/public/weddings/expiry-anchor")).StatusCode);
        clock.Now = createdAt.AddDays(7).AddTicks(1);
        Assert.Equal(HttpStatusCode.Gone, (await anonymous.GetAsync("/api/public/weddings/expiry-anchor")).StatusCode);
        clock.Now = boundary.AddYears(10);
        Assert.Equal(HttpStatusCode.Gone, (await anonymous.GetAsync("/api/public/weddings/expiry-anchor")).StatusCode);
        settings.SetMainEvent(anchor, "Shared anchor", "Shared address"); await db.SaveChangesAsync();
        await using var scope = factory.Services.CreateAsyncScope();
        Assert.False(await scope.ServiceProvider.GetRequiredService<IWeddingEntitlements>().PublicLinkOpenAsync(w.Slug, default));
        // Legacy Weddings without an active/history subscription keep the existing unlimited behavior.
        await db.Set<Subscription>().Where(x => x.WeddingId == w.Id).ExecuteDeleteAsync();
        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync("/api/public/weddings/expiry-anchor")).StatusCode);
    });

    private sealed class ClosedTokenCaller : Microsoft.AspNetCore.SignalR.HubCallerContext
    {
        public override string ConnectionId => "closed-token";
        public override string? UserIdentifier => null;
        public override System.Security.Claims.ClaimsPrincipal? User => null;
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override Microsoft.AspNetCore.Http.Features.IFeatureCollection Features { get; } = new Microsoft.AspNetCore.Http.Features.FeatureCollection();
        public override CancellationToken ConnectionAborted => CancellationToken.None;
        public override void Abort() { }
    }

    private sealed class NoTransport : IInvitationChannelSender
    {
        public bool IsAvailable(string channel) => true;
        public string ProviderNameFor(string channel) => channel == "SMS" ? "TEXTBEE" : "SMTP";
        public Task<InvitationDeliveryReceipt> SendAsync(InvitationOutboundMessage message, CancellationToken ct) => throw new InvalidOperationException("This deletion fixture never dispatches messages.");
    }

    private sealed class FailingCleanup : IReceptionLifecyclePublisher
    {
        public int Attempts { get; private set; }
        public Task FencedAsync(Guid w, Guid r, Guid op, CancellationToken ct) => Task.CompletedTask;
        public Task DeletedAsync(Guid w, Guid r, Guid op, CancellationToken ct)
        { Attempts++; if (Attempts == 1) throw new IOException("Synthetic broadcast fault"); return Task.CompletedTask; }
    }

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task DispatchFenceUncertaintyReconciliationAndPostCommitCleanupRecoverWithoutResend() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync(); var cleanup = new FailingCleanup();
        await using var baseline = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration: Configuration());
        await using var factory = Factory(baseline, cleanup);
        using var owner = await CoHostPermissionTests.SignIn(factory, "reconciliation-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "reconciliation"); var r = await Reception(owner, wedding.Id, "GROOM");
        var guest = await Guest(owner, wedding.Id, r.Id, "Dispatch recipient"); var now = DateTimeOffset.UtcNow;
        var batch = new InvitationSendBatch { Id = Guid.NewGuid(), WeddingId = wedding.Id, RequestedBy = wedding.OwnerUserId, IdempotencyKey = "dispatch", RequestHash = new string('a', 64), Channels = "SMS", CreatedAt = now };
        db.Add(batch); db.Entry(batch).Property("ReceptionId").CurrentValue = r.Id;
        var job = new InvitationSendJob { Id = Guid.NewGuid(), BatchId = batch.Id, WeddingId = wedding.Id, ReceptionInvitationId = guest.Id,
            Channel = "SMS", Recipient = "+84901234567", Content = "Stored immutable SMS", CreatedAt = now, NextAttemptAt = now };
        db.Add(job); db.Entry(job).Property("ReceptionId").CurrentValue = r.Id; await db.SaveChangesAsync();
        var lease = Guid.NewGuid();
        await using (var worker = factory.Services.CreateAsyncScope())
        {
            var store = worker.ServiceProvider.GetRequiredService<IInvitationMessagingStore>();
            Assert.Single(await store.ClaimDueAsync(lease, 10, default, true, "TEXTBEE"));
            Assert.True(await store.CanDispatchAsync(job.Id, lease, default));
            Assert.False(await store.CanDispatchAsync(job.Id, lease, default)); // one durable admission per attempt
            await store.MarkUnknownAsync(job.Id, lease, "SYNTHETIC_UNKNOWN", default);
        }
        var operation = await Delete(owner, wedding.Id, r.Id, "uncertain-key");
        await Pump(factory, operation.Id);
        var status = await Read<ReceptionDeletionStatus>(await owner.GetAsync($"/api/weddings/{wedding.Id}/receptions/deletion-operations/{operation.Id}"));
        Assert.Equal("NEEDS_REVIEW", status.Stage); Assert.Null(status.CompletedAt); Assert.Null(status.NextAttemptAt);
        Assert.True(await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AnyAsync(g => g.Id == guest.Id));
        Assert.Equal(WeddingReceptionStatus.DELETING, (await db.Set<WeddingReception>().AsNoTracking().SingleAsync()).Status);
        var attempt = Assert.Single(status.Dispatches!);
        var badProof = new ResolveReceptionDispatch(job.Id, "INVITATION", Guid.NewGuid(), "ACCEPTED", "synthetic-provider-ticket", true, "synthetic-provider-id");
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions/deletion-operations/{operation.Id}/reconcile", badProof)).StatusCode);
        await Read<ReceptionDeletionStatus>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions/deletion-operations/{operation.Id}/reconcile", badProof with { ExpectedAttemptId = attempt.AttemptId }));
        await Pump(factory, operation.Id);
        status = await Read<ReceptionDeletionStatus>(await owner.GetAsync($"/api/weddings/{wedding.Id}/receptions/deletion-operations/{operation.Id}"));
        Assert.Equal("CLEANUP_PENDING", status.Stage); Assert.Null(status.CompletedAt);
        Assert.False(await db.Set<WeddingReception>().AnyAsync(x => x.Id == r.Id)); // purge committed, completion is still withheld
        await Read<ReceptionDeletionStatus>(await owner.PostAsync(Root(wedding.Id, r.Id) + $"/deletion-operations/{operation.Id}/retry", null));
        await Pump(factory, operation.Id);
        status = await Read<ReceptionDeletionStatus>(await owner.GetAsync($"/api/weddings/{wedding.Id}/receptions/deletion-operations/{operation.Id}")); Assert.Equal("COMPLETED", status.Stage);
        await using var callback = factory.Services.CreateAsyncScope();
        var receipts = callback.ServiceProvider.GetRequiredService<ITextbeeDeliveryStore>();
        Assert.True(await receipts.ApplyStatusAsync("synthetic-provider-id", "+84901234567", "DELIVERED", null, now.AddHours(1), null, null, default));
        Assert.True(await receipts.ApplyStatusAsync("synthetic-provider-id", "+84901234567", "DELIVERED", null, now.AddHours(1), null, null, default));
        Assert.Equal("DELIVERED", (await db.Set<InvitationDeliveryConsumption>().AsNoTracking().SingleAsync()).ProviderStatus);
        Assert.Equal(1, (await owner.GetFromJsonAsync<WeddingPlanDto>($"/api/weddings/{wedding.Id}/plan"))!.Usage.SmsInvites);
        Assert.False(await db.InvitationSendJobs.IgnoreQueryFilters().AnyAsync()); Assert.Equal(2, cleanup.Attempts);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task PurgeFaultRollsBackRetentionAndNarrowHistoryGuardRejectsOtherReception() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var baseline = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration: Configuration()); await using var factory = Factory(baseline);
        using var owner = await CoHostPermissionTests.SignIn(factory, "rollback-owner"); var w = await CoHostPermissionTests.CreateWedding(db, owner, "rollback");
        var a = await Reception(owner, w.Id, "GROOM"); var b = await Reception(owner, w.Id, "BRIDE");
        var ga = await Guest(owner, w.Id, a.Id, "Groom history"); var gb = await Guest(owner, w.Id, b.Id, "Bride history");
        await RecordAttendance(owner, w.Id, a.Id, ga.Id);
        await RecordAttendance(owner, w.Id, b.Id, gb.Id);
        // Purging a reception must also remove its archived guests, whose query filter hides them.
        var gaEntity = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().SingleAsync(x => x.Id == ga.Id);
        var retiredGuest = new Guest { Id = Guid.NewGuid(), ReceptionInvitationId = ga.Id, WeddingId = w.Id,
            PartyId = gaEntity.PartyId, InvitationOrder = 2, FullName = "Retired guest", ArchivedAt = DateTimeOffset.UtcNow };
        db.Add(retiredGuest);
        await db.SaveChangesAsync();
        var operation = await Delete(owner, w.Id, a.Id, "rollback-key");
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE inviteme.reception_deletion_operations SET \"Stage\"='DRAINING' WHERE \"Id\"={operation.Id}");
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT set_config('inviteme.reception_purge_operation', {operation.Id.ToString()}, true)");
            await Assert.ThrowsAnyAsync<Exception>(() => db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM inviteme.rsvp_response_history WHERE rsvp_id IN (SELECT id FROM inviteme.rsvp_responses WHERE guest_id={gb.Id})"));
            await tx.RollbackAsync();
        }
        await db.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION inviteme.synthetic_purge_fault() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'synthetic purge fault'; END; $$;
            CREATE TRIGGER synthetic_purge_fault BEFORE DELETE ON inviteme.reception_invitations FOR EACH ROW EXECUTE FUNCTION inviteme.synthetic_purge_fault();
            """);
        await Pump(factory, operation.Id);
        var status = await Read<ReceptionDeletionStatus>(await owner.GetAsync($"/api/weddings/{w.Id}/receptions/deletion-operations/{operation.Id}"));
        Assert.Equal("PURGE_RETRY", status.Stage); Assert.Null(status.CompletedAt);
        Assert.Equal(2, await db.Set<RsvpResponseHistory>().CountAsync()); Assert.Empty(await db.Set<RevokedInvitationToken>().ToListAsync());
        Assert.True(await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AnyAsync(g => g.Id == ga.Id));
        for (var attempt = 0; attempt < 4; attempt++) await Pump(factory, operation.Id);
        status = await Read<ReceptionDeletionStatus>(await owner.GetAsync($"/api/weddings/{w.Id}/receptions/deletion-operations/{operation.Id}"));
        Assert.Equal("NEEDS_REVIEW", status.Stage); Assert.Null(status.NextAttemptAt); Assert.Null(status.CompletedAt); Assert.Equal(5, status.AttemptCount);
        Assert.Equal(2, await db.Set<RsvpResponseHistory>().CountAsync()); Assert.Empty(await db.Set<RevokedInvitationToken>().ToListAsync());
        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER synthetic_purge_fault ON inviteme.reception_invitations; DROP FUNCTION inviteme.synthetic_purge_fault();");
        await Read<ReceptionDeletionStatus>(await owner.PostAsync(Root(w.Id, a.Id) + $"/deletion-operations/{operation.Id}/retry", null)); await Pump(factory, operation.Id);
        Assert.Equal("COMPLETED", (await Read<ReceptionDeletionStatus>(await owner.GetAsync($"/api/weddings/{w.Id}/receptions/deletion-operations/{operation.Id}"))).Stage);
        Assert.False(await db.Set<Guest>().IgnoreQueryFilters().AnyAsync(x => x.Id == retiredGuest.Id));
        Assert.Equal(1, await db.Set<RsvpResponseHistory>().CountAsync()); Assert.True(await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AnyAsync(g => g.Id == gb.Id));
        await using var guard = await db.Database.BeginTransactionAsync();
        await Assert.ThrowsAnyAsync<Exception>(() => db.Database.ExecuteSqlRawAsync("TRUNCATE inviteme.rsvp_response_history")); await guard.RollbackAsync();
    });

    private static async Task<PlanningGuestDto> Guest(HttpClient owner, Guid w, Guid r, string name, int people = 1)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Root(w, r) + "/guest-planning/guests")
        { Content = JsonContent.Create(new CreatePlanningGuest(name, ExpectedPeople: people, Email: name.Replace(" ", "") + "@example.test").Named()) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString()); return await Read<PlanningGuestDto>(await owner.SendAsync(request));
    }

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task PopulatedDeletionReleases450To300AndPreservesSharedFinancialCommunicationAndLegacyData() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var baseline = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration: Configuration());
        await using var factory = Factory(baseline);
        using var owner = await CoHostPermissionTests.SignIn(factory, "purge-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "reception-purge"); var w = wedding.Id; var now = DateTimeOffset.UtcNow;
        var free = await db.Plans.SingleAsync(p => p.Code == Plan.Free); free.Update(free.Name, 0, (PlanLimits.Unlimited with { GuestPlaces = 500 }).ToJson(), Plan.Active);
        db.Add(Subscription.ForWedding(wedding.OwnerUserId, free.Id, w, now));
        var shared = WeddingSettings.Create(w); shared.SetSettingsJson("{\"shared\":\"preserve\"}"); shared.SetMainEvent(new DateTimeOffset(2027, 8, 20, 12, 0, 0, TimeSpan.Zero), "Shared venue", "Shared address");
        shared.SaveWebsiteDraft("{\"title\":\"Shared Story\"}"); shared.PublishWebsite(); db.Add(shared);
        var storyEvent = WeddingEvent.Create(w, "Shared ceremony", null, now.AddMonths(3), null, "Asia/Ho_Chi_Minh", "Story venue", "Story address", null, 0); db.Add(storyEvent);
        await db.SaveChangesAsync();
        var groom = await Reception(owner, w, "GROOM"); var bride = await Reception(owner, w, "BRIDE"); var joint = await Reception(owner, w, "JOINT");
        var target = await Guest(owner, w, bride.Id, "Bride recipient", 10);
        foreach (var tuple in new[] { (groom.Id, 20), (bride.Id, 14), (joint.Id, 10) })
            for (var i = 0; i < tuple.Item2; i++)
            {
                var guest = new ReceptionInvitation { Id = Guid.NewGuid(), WeddingId = w, PartyId = Guid.NewGuid(), RecipientName = $"Synthetic {tuple.Id}-{i}",
                    InvitationToken = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Guid.NewGuid().ToByteArray())).ToLowerInvariant() };
                guest.Members.AddRange(Enumerable.Range(1, 10).Select(order => new Guest { Id = Guid.NewGuid(), WeddingId = w, PartyId = guest.PartyId,
                    ReceptionInvitationId = guest.Id, InvitationOrder = order, FullName = $"Synthetic {tuple.Id}-{i}-{order}" }));
                db.Add(guest); db.Entry(guest).Property("ReceptionId").CurrentValue = tuple.Id;
            }
        var legacy = new ReceptionInvitation { Id = Guid.NewGuid(), WeddingId = w, RecipientName = "Archived legacy retained", AdditionalGuestAllowance = 1, ArchivedAt = now, InvitationToken = new string('d', 64), Version = 7 }; db.Add(legacy);
        await db.SaveChangesAsync();
        var keep = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking().FirstAsync(g => EF.Property<Guid?>(g, "ReceptionId") == groom.Id);
        var token = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Where(g => g.Id == target.Id).Select(g => g.InvitationToken).SingleAsync();
        await RecordAttendance(owner, w, bride.Id, target.Id);
        async Task<PlanningSeatingDto> Table(Guid r) => await Read<PlanningSeatingDto>(await owner.PatchAsJsonAsync(Root(w, r) + "/guest-planning/seating-plan", new ChangePlanningSeating(0, "CREATE_TABLE", Name: "Table", Capacity: 10)));
        var targetPlan = await Table(bride.Id); await Table(groom.Id);
        var position = targetPlan.Places.First(p => p.GuestId == target.Id).Id;
        await Read<CheckInResultDto>(await owner.PostAsJsonAsync(Root(w, bride.Id) + "/guest-planning/check-ins", new CheckInGuests(null, target.Id, [position])));
        var card = await Read<InvitationDesignDto>(await owner.PutAsJsonAsync(Root(w, bride.Id) + "/invitation-design", new SaveInvitationDesign(0, PublicationLifecycleTests.Design("Bride card"))));
        await Read<InvitationDesignDto>(await owner.PostAsJsonAsync(Root(w, bride.Id) + "/invitation-design/publish", new PublishInvitationDesign(card.Version, 0)));
        var targetEntity = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().SingleAsync(g => g.Id == target.Id); targetEntity.GiftTransferCode = "MGABCDEFGH";
        var account = GiftBankAccount.Create(w, "970422", "MBBank", "1234567", "Synthetic owner", null, now); account.LinkBankHub("synthetic-account"); db.Add(account);
        db.Add(GiftBankHub.Create(w, "synthetic-company", now));
        var gift = Gift.Recorded(w, target.Id, target.RecipientName, "CASH", 100_000, "Retained", wedding.OwnerUserId, now, now); db.Add(gift);
        var walkInDeskGift = Gift.Recorded(w, null, "Khách Vãng Lai Nhà Gái", "CASH", 250_000, "Walk-in retained", wedding.OwnerUserId, now, now).RecordedAtReception(bride.Id); db.Add(walkInDeskGift);
        var transaction = GiftTransaction.Create("SEPAY", 80001, "MBBank", "1234567", null, "Synthetic evidence", "in", 100_000, "proof", now, "{\"synthetic\":true}", now);
        transaction.Resolve(GiftTransaction.Matched, w, gift.Id); db.Add(transaction); await db.SaveChangesAsync();
        var proof = GiftProof.FromGuest(w, target.Id, gift.Id, "synthetic-proof.jpg", "image/jpeg", 100, now); db.Add(proof); await db.SaveChangesAsync(); gift.AttachProof(proof.Id);
        var template = ThankYouTemplate.Create(w, wedding.OwnerUserId, "Cảm ơn {{GuestName}}.", "WARM", "synthetic", null, null, false, now); template.Approve(wedding.OwnerUserId, now); db.Add(template);
        var batch = ThankYouSendBatch.Create(w, new string('a', 64), new string('b', 64), now); db.Add(batch);
        var sent = ThankYouSendJob.CreateForTemplate(batch.Id, w, template.Id, target.Id, "EMAIL", "bride@example.test", "Historical content", "Immutable historical letter", now);
        var lease = Guid.NewGuid(); sent.Claim(lease, now, TimeSpan.FromMinutes(2)); sent.MarkSent(lease, "synthetic-delivered", now); db.Add(sent);
        var smsHistory = ThankYouSendJob.CreateForTemplate(batch.Id, w, template.Id, target.Id, "SMS", "+84901234567", "Historical SMS", "Immutable SMS thank-you letter", now);
        var smsLease = Guid.NewGuid(); smsHistory.Claim(smsLease, now, TimeSpan.FromMinutes(2)); smsHistory.SetProviderNameForClaim("TEXTBEE"); smsHistory.MarkAccepted(smsLease, "TEXTBEE", "retained-thank-you-sms", now); db.Add(smsHistory);
        var pendingBatch = ThankYouSendBatch.Create(w, new string('c', 64), new string('d', 64), now); db.Add(pendingBatch);
        var pendingTarget = ThankYouSendJob.CreateForTemplate(pendingBatch.Id, w, template.Id, target.Id, "EMAIL", "pending-bride@example.test", "Queued target", "Cancelled target snapshot", now); db.Add(pendingTarget);
        var otherJob = ThankYouSendJob.CreateForTemplate(batch.Id, w, template.Id, keep.Id, "EMAIL", "groom@example.test", "Other content", "Other letter", now); db.Add(otherJob);
        var sendBatch = new InvitationSendBatch { Id = Guid.NewGuid(), WeddingId = w, RequestedBy = wedding.OwnerUserId, IdempotencyKey = "synthetic", RequestHash = new string('e', 64), Channels = "EMAIL", Subject = "Snapshot", ContentTemplate = "Snapshot", CreatedAt = now };
        db.Add(sendBatch); db.Entry(sendBatch).Property("ReceptionId").CurrentValue = bride.Id;
        var inviteJob = new InvitationSendJob { Id = Guid.NewGuid(), BatchId = sendBatch.Id, WeddingId = w, ReceptionInvitationId = target.Id, Channel = "EMAIL", Recipient = "bride@example.test", Subject = "Snapshot", Content = "Snapshot", Status = "PENDING", CreatedAt = now, NextAttemptAt = now };
        db.Add(inviteJob); db.Entry(inviteJob).Property("ReceptionId").CurrentValue = bride.Id; await db.SaveChangesAsync();
        var before = (await owner.GetFromJsonAsync<WeddingPlanDto>($"/api/weddings/{w}/plan"))!;
        Assert.Equal(450, before.Usage.GuestPlaces);
        var sharedBefore = JsonSerializer.Serialize(await db.WeddingSettings.AsNoTracking().SingleAsync(s => s.WeddingId == w));
        var preview = await Read<ReceptionDeletionImpact>(await owner.GetAsync(Root(w, bride.Id) + "/deletion-preview"));
        Assert.True(preview.AdmissionEnabled); Assert.Equal((450, 300, 15, 150, 1), (preview.CurrentGuestPlaces, preview.ProjectedGuestPlaces, preview.Guests, preview.InvitedPlaces, preview.Tables));
        var operation = await Read<ReceptionDeletionStatus>(await Submit(owner, w, bride.Id, preview, "populated-key"));
        Assert.Equal(450, (await owner.GetFromJsonAsync<WeddingPlanDto>($"/api/weddings/{w}/plan"))!.Usage.GuestPlaces);
        Assert.Equal(HttpStatusCode.Conflict, (await owner.GetAsync(Root(w, bride.Id) + "/guest-planning/guests")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Submit(owner, w, bride.Id, preview with { ReceptionVersion = preview.ReceptionVersion + 1 }, "populated-key")).StatusCode);
        await Task.WhenAll(Pump(factory, operation.Id), Pump(factory, operation.Id));
        var completed = await Read<ReceptionDeletionStatus>(await owner.GetAsync($"/api/weddings/{w}/receptions/deletion-operations/{operation.Id}"));
        Assert.Equal("COMPLETED", completed.Stage); Assert.NotNull(completed.CompletedAt);
        Assert.Equal(operation.Id, (await Read<ReceptionDeletionStatus>(await Submit(owner, w, bride.Id, preview, "populated-key"))).Id);
        await Pump(factory, operation.Id);
        var after = (await owner.GetFromJsonAsync<WeddingPlanDto>($"/api/weddings/{w}/plan"))!;
        Assert.Equal(300, after.Usage.GuestPlaces); Assert.Equal(before.Usage.SeatingTables - 1, after.Usage.SeatingTables); Assert.Equal(before.Usage.EmailInvites, after.Usage.EmailInvites);
        Assert.False(await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AnyAsync(g => EF.Property<Guid?>(g, "ReceptionId") == bride.Id));
        Assert.False(await db.Set<RsvpResponseHistory>().AnyAsync(h => h.ActorGuestId == target.Id));
        var retained = await db.Set<Gift>().AsNoTracking().SingleAsync(g => g.Id == gift.Id);
        Assert.Equal((100_000L, proof.Id, target.Id), (retained.AmountReceived, retained.ProofId, retained.SourceGuestId)); Assert.Null(retained.GuestId);
        var retainedWalkInGift = await db.Set<Gift>().AsNoTracking().SingleAsync(g => g.Id == walkInDeskGift.Id);
        Assert.Equal((250_000L, "Khách Vãng Lai Nhà Gái"), (retainedWalkInGift.AmountReceived, retainedWalkInGift.GiverName));
        Assert.Null(retainedWalkInGift.ReceptionId); Assert.Null(retainedWalkInGift.GuestId);
        var retainedProof = await db.Set<GiftProof>().AsNoTracking().SingleAsync(p => p.Id == proof.Id); Assert.Null(retainedProof.GuestId); Assert.Equal(target.Id, retainedProof.SourceGuestId);
        var retainedLetter = await db.ThankYouSendJobs.AsNoTracking().SingleAsync(j => j.Id == sent.Id); Assert.Null(retainedLetter.GuestId); Assert.Equal(target.Id, retainedLetter.SourceGuestId); Assert.Equal("Immutable historical letter", retainedLetter.LetterSnapshot);
        Assert.Equal(ThankYouSendJob.Pending, (await db.ThankYouSendJobs.AsNoTracking().SingleAsync(j => j.Id == otherJob.Id)).Status);
        var cancelledTarget = await db.ThankYouSendJobs.AsNoTracking().SingleAsync(j => j.Id == pendingTarget.Id);
        Assert.Equal(ThankYouSendJob.Failed, cancelledTarget.Status); Assert.Equal("RECEPTION_DELETION_PENDING", cancelledTarget.ErrorCode);
        Assert.Null(cancelledTarget.GuestId); Assert.Equal(target.Id, cancelledTarget.SourceGuestId); Assert.Equal("Cancelled target snapshot", cancelledTarget.LetterSnapshot);
        Assert.Equal(1, await db.Set<GiftTransaction>().CountAsync()); Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(System.Text.Json.Nodes.JsonNode.Parse(transaction.RawPayload), System.Text.Json.Nodes.JsonNode.Parse((await db.Set<GiftTransaction>().AsNoTracking().SingleAsync()).RawPayload)));
        Assert.Equal(1, await db.Set<GiftBankAccount>().CountAsync()); Assert.Equal(1, await db.Set<GiftBankHub>().CountAsync()); Assert.Equal(1, await db.Set<ThankYouTemplate>().CountAsync());
        Assert.Equal(sharedBefore, JsonSerializer.Serialize(await db.WeddingSettings.AsNoTracking().SingleAsync(s => s.WeddingId == w)));
        Assert.Equal(storyEvent.EventKey, (await db.WeddingEvents.AsNoTracking().SingleAsync()).EventKey);
        Assert.Equal(7, (await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking().SingleAsync(g => g.Id == legacy.Id)).Version);
        Assert.Equal(keep.InvitationToken, (await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking().SingleAsync(g => g.Id == keep.Id)).InvitationToken);
        using var anonymous = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        foreach (var path in new[] { $"/api/guest-invitations/{token}", $"/api/guest-invitations/{token}/qr", $"/api/guest-invitations/{token}/seats", $"/api/rsvp/{token}", $"/api/guest-thank-you/{token}", $"/api/gifts/{token}" })
            Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync(path)).StatusCode);
        await using var scope = factory.Services.CreateAsyncScope();
        var publicHub = new InviteMe.Api.Hubs.PublicWeddingHub(scope.ServiceProvider.GetRequiredService<InviteMeDbContext>()) { Context = new ClosedTokenCaller() };
        await Assert.ThrowsAsync<Microsoft.AspNetCore.SignalR.HubException>(() => publicHub.JoinInvitation(token!));
        var bank = scope.ServiceProvider.GetRequiredService<InviteMe.Application.Ports.Gifts.IGiftStore>();
        Assert.True(await bank.OwnTransferCodeAsync(w, "MGABCDEFGH", default));
        var incoming = new InviteMe.Application.Features.Gifts.SePayWebhookPayload(80002, "MBBank", null, "1234567", null, "MGABCDEFGH", "MGABCDEFGH", "in", null, 50_000, 0, "late-synthetic");
        var matched = await bank.ProcessWebhookAsync(incoming, "{\"late\":true}", default);
        Assert.True(matched.Paid); Assert.Equal(w, matched.WeddingId);
        Assert.True((await bank.ProcessWebhookAsync(incoming, "{\"late\":true}", default)).Replayed);
        var smsReceipts = scope.ServiceProvider.GetRequiredService<ITextbeeDeliveryStore>();
        Assert.True(await smsReceipts.ApplyStatusAsync("retained-thank-you-sms", "+84901234567", "DELIVERED", null, now.AddHours(1), null, null, default));
        Assert.Equal("DELIVERED", (await db.ThankYouSendJobs.AsNoTracking().SingleAsync(j => j.Id == smsHistory.Id)).Status);
        Assert.Equal("Immutable SMS thank-you letter", (await db.ThankYouSendJobs.AsNoTracking().SingleAsync(j => j.Id == smsHistory.Id)).LetterSnapshot);
        Assert.Equal("DELIVERED", (await db.Set<ReceptionDispatchReceipt>().AsNoTracking().SingleAsync(j => j.JobId == smsHistory.Id)).Status);
        var recreated = await Reception(owner, w, "BRIDE"); Assert.NotEqual(bride.Id, recreated.Id);
        var reused = new ReceptionInvitation { Id = Guid.NewGuid(), WeddingId = w, RecipientName = "Forced token reuse", AdditionalGuestAllowance = 1, InvitationToken = token };
        db.Add(reused); db.Entry(reused).Property("ReceptionId").CurrentValue = recreated.Id;
        await Assert.ThrowsAsync<InviteMe.Application.Common.Errors.ApplicationProblemException>(() => db.SaveChangesAsync()); db.Entry(reused).State = EntityState.Detached;
    });
}
