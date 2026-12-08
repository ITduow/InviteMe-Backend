using FluentValidation;
using System.Diagnostics;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using InviteMe.Application.Common.Behaviors;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Gifts;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Application.Ports.Gifts;
using InviteMe.Application.Ports.Rsvps;
using InviteMe.Domain.Audit;
using InviteMe.Domain.CheckIn;
using InviteMe.Domain.Gifts;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.Weddings;
using InviteMe.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace InviteMe.Infrastructure.Rsvps;

internal sealed record DemoGuest(Guid Id, string Token, string Decision, int PartySize, string? DietaryNote,
    bool SendGift, long Amount, bool AlreadyResponded, bool AlreadyGifted);
internal sealed record DemoRun(Guid WeddingId, Guid ReceptionId, Guid Actor, StartDemoRsvp Input, DemoGuest[] Guests);

/// <summary>Owner-operated demo runner. Queue/progress are process-local; real guest responses and gifts are skipped untouched, while persisted RSVP markers and gift keys allow safe reruns.</summary>
public sealed class DemoRsvpJob(IServiceScopeFactory scopes,
    ILogger<DemoRsvpJob> logger) : BackgroundService, IDemoRsvpRunner
{
    public const string Marker = "[DEMO_RSVP_V1]";
    private readonly Channel<DemoRun> queue = Channel.CreateBounded<DemoRun>(new BoundedChannelOptions(20)
        { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly ConcurrentDictionary<(Guid, Guid), DemoRsvpProgress> progress = new();
    private readonly SemaphoreSlim gate = new(1, 1);

    public static int DeclinedCount(int total) => NonAttendingCounts(total).Declined;

    public static int AttendingPartySize(int index, int expectedPeople) =>
        expectedPeople <= 1 ? 1 : index % 5 == 2 ? expectedPeople - 1 : expectedPeople;

    public static (int Declined, int Maybe) NonAttendingCounts(int total)
    {
        if (total <= 0) return (0, 0);
        var nonAccepted = (int)Math.Round(total * .05, MidpointRounding.AwayFromZero);
        var declined = (nonAccepted + 1) / 2;
        return (declined, nonAccepted - declined);
    }

    public static HashSet<int> SpreadIndices(int total, int count, int offset = 0)
    {
        var indices = new HashSet<int>();
        if (total <= 0 || count <= 0) return indices;
        if (count >= total)
        {
            for (var i = 0; i < total; i++) indices.Add(i);
            return indices;
        }
        var shift = ((offset % total) + total) % total;
        for (var k = 0; k < count; k++)
            indices.Add(((int)((k + 0.5) * total / count) + shift) % total);
        return indices;
    }

    public static string GiftKey(Guid receptionId, Guid guestId) => $"demo-rsvp-v1:{receptionId:N}:{guestId:N}";

    public DemoRsvpProgress Get(Guid weddingId, Guid receptionId) => progress.GetValueOrDefault((weddingId, receptionId))
        ?? new(weddingId, receptionId, "NOT_STARTED", 0, 0, 0, 0);

    public async Task<DemoRsvpProgress> StartAsOwnerAsync(Guid weddingId, Guid receptionId, Guid? userId, StartDemoRsvp input, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ReceptionExecutionContext>().Bind(weddingId, receptionId);
        var db = scope.ServiceProvider.GetRequiredService<InviteMeDbContext>();
        await RequireOwnerAsync(db, userId, weddingId, ct);
        var rsvps = scope.ServiceProvider.GetRequiredService<RsvpHandler>();
        return await StartAsync(weddingId, receptionId, userId!.Value, input, db, rsvps, ct);
    }

    public async Task<DemoRsvpProgress> GetAsOwnerAsync(Guid weddingId, Guid receptionId, Guid? userId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<InviteMeDbContext>();
        await RequireOwnerAsync(db, userId, weddingId, ct);
        return Get(weddingId, receptionId);
    }

    public async Task<DemoRsvpProgress> ResetAsOwnerAsync(Guid weddingId, Guid receptionId, Guid? userId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ReceptionExecutionContext>().Bind(weddingId, receptionId);
        var db = scope.ServiceProvider.GetRequiredService<InviteMeDbContext>();
        await RequireOwnerAsync(db, userId, weddingId, ct);

        await gate.WaitAsync(ct);
        try
        {
            if (Get(weddingId, receptionId).Status is "QUEUED" or "RUNNING")
                throw Problem("DEMO_ALREADY_RUNNING", "Cannot reset demo data while a demo job is queued or running.");

            await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
            await connection.OpenAsync(ct);
            var lockKey = BitConverter.ToInt64(SHA256.HashData(Encoding.UTF8.GetBytes($"demo-rsvp:{weddingId}:{receptionId}")), 0);
            await using var lockCmd = new NpgsqlCommand("SELECT pg_try_advisory_lock(@key)", connection);
            lockCmd.Parameters.AddWithValue("key", lockKey);
            if (await lockCmd.ExecuteScalarAsync(ct) is not true)
                throw Problem("DEMO_ALREADY_RUNNING", "Another server is running this wedding's demo.");

            try
            {
                if (!await db.Set<WeddingReception>().AsNoTracking()
                    .AnyAsync(x => x.Id == receptionId && x.WeddingId == weddingId && x.Status == WeddingReceptionStatus.ACTIVE, ct))
                    throw Problem("DEMO_RECEPTION_INVALID", "An active reception is required.");

                var removedRsvps = 0;
                var removedGifts = 0;
                await using (var tx = await db.Database.BeginTransactionAsync(ct))
                {
                    _ = await db.Weddings.FromSqlInterpolated($"SELECT * FROM inviteme.weddings WHERE id={weddingId} FOR UPDATE")
                        .SingleOrDefaultAsync(ct);

                    var invitations = await db.Set<ReceptionInvitation>().Include(x => x.Party)
                        .Where(x => x.WeddingId == weddingId && x.ArchivedAt == null)
                        .ToListAsync(ct);
                    var invIds = invitations.Select(x => x.Id).ToArray();
                    var leaderByInvId = invitations.ToDictionary(x => x.Id, x => x.Party?.LeaderGuestId);

                    var checkedInInvIds = invIds.Length == 0
                        ? []
                        : (await db.Set<GuestCheckIn>().AsNoTracking()
                            .Where(x => x.WeddingId == weddingId && invIds.Contains(x.GuestId))
                            .Select(x => x.GuestId).Distinct().ToListAsync(ct)).ToHashSet();

                    var demoRsvps = invIds.Length == 0
                        ? []
                        : await db.Set<RsvpResponse>().AsNoTracking()
                            .Where(x => x.WeddingId == weddingId && invIds.Contains(x.GuestId)
                                && !checkedInInvIds.Contains(x.GuestId) && x.Note == Marker)
                            .Select(x => new { x.Id, x.GuestId })
                            .ToListAsync(ct);

                    if (demoRsvps.Count > 0)
                    {
                        var demoInvIds = demoRsvps.Select(x => x.GuestId).ToArray();
                        var demoRsvpIds = demoRsvps.Select(x => x.Id).ToArray();
                        var demoSlots = await db.Set<InvitationSlot>()
                            .Where(s => demoInvIds.Contains(s.InvitationId) && s.ArchivedAt == null)
                            .ToListAsync(ct);
                        var demoSlotIds = demoSlots.Select(s => s.Id).ToArray();

                        if (demoSlotIds.Length > 0)
                        {
                            await db.Set<SlotDietaryNote>()
                                .Where(n => demoSlotIds.Contains(n.ParticipantId) && n.Note == "Ăn chay (dữ liệu demo)")
                                .ExecuteDeleteAsync(ct);
                        }

                        foreach (var slot in demoSlots)
                        {
                            slot.AttendanceStatus = "PENDING";
                            if (slot.GuestId is { } personId)
                            {
                                var isLeader = leaderByInvId.TryGetValue(slot.InvitationId, out var lid) && lid == personId;
                                slot.Register(isLeader ? "PRIMARY" : "COMPANION");
                            }
                            else
                            {
                                slot.ParticipantId = null;
                                slot.Role = "UNASSIGNED";
                            }
                        }
                        await db.SaveChangesAsync(ct);

                        await db.Database.ExecuteSqlRawAsync("SET LOCAL inviteme.allow_wedding_purge = 'on'", ct);
                        await db.Set<RsvpResponseHistory>().Where(h => demoRsvpIds.Contains(h.RsvpId)).ExecuteDeleteAsync(ct);
                        removedRsvps = await db.Set<RsvpResponse>().Where(r => demoRsvpIds.Contains(r.Id)).ExecuteDeleteAsync(ct);
                    }

                    var keyPrefix = $"H:demo-rsvp-v1:{receptionId:N}:";
                    removedGifts = await db.Set<Gift>()
                        .Where(g => g.WeddingId == weddingId && g.Message == Marker
                            && (g.ReceptionId == receptionId
                                || (g.IdempotencyKey != null && g.IdempotencyKey.StartsWith(keyPrefix))
                                || (g.GuestId != null && invIds.Contains(g.GuestId.Value))))
                        .ExecuteDeleteAsync(ct);

                    if (removedRsvps > 0 || removedGifts > 0)
                    {
                        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "wedding_receptions", receptionId, "DEMO_RSVP_RESET", userId,
                            metadata: System.Text.Json.JsonSerializer.Serialize(new { removedRsvps, removedGifts })));
                        await db.SaveChangesAsync(ct);
                    }

                    await tx.CommitAsync(ct);
                }

                progress.TryRemove((weddingId, receptionId), out _);
                var publisher = scope.ServiceProvider.GetRequiredService<IPlanningChangePublisher>();
                await publisher.PublishAsync(weddingId, new("ReceptionDataChanged", receptionId), ct);
                if (removedRsvps > 0)
                    await publisher.PublishAsync(weddingId, new(RsvpHandler.RsvpChanged, receptionId), ct);
                if (removedGifts > 0)
                    await publisher.PublishAsync(weddingId, new(GiftRules.ReceivedEvent, receptionId), ct);
                return Get(weddingId, receptionId);
            }
            finally
            {
                await using var unlockCmd = new NpgsqlCommand("SELECT pg_advisory_unlock(@key)", connection);
                unlockCmd.Parameters.AddWithValue("key", lockKey);
                await unlockCmd.ExecuteScalarAsync(CancellationToken.None);
            }
        }
        finally { gate.Release(); }
    }

    private static async Task RequireOwnerAsync(InviteMeDbContext db, Guid? userId, Guid weddingId, CancellationToken ct)
    {
        if (userId is null || !await db.Weddings.AnyAsync(x => x.Id == weddingId && x.OwnerUserId == userId && x.Status != "DELETING", ct))
            throw new ApplicationProblemException(ProblemKind.Forbidden, "DEMO_OWNER_REQUIRED", "Only the wedding owner can run or inspect this demo.");
    }

    public async Task<DemoRsvpProgress> StartAsync(Guid weddingId, Guid receptionId, Guid actor, StartDemoRsvp input,
        InviteMeDbContext db, RsvpHandler rsvps, CancellationToken ct)
    {
        if (!double.IsFinite(input.DelaySeconds) || input.DelaySeconds is < 0 or > 60
            || !double.IsFinite(input.GiftRate) || input.GiftRate is < 0 or > 1
            || input.DefaultGiftAmount is < Gift.MinAmount or > Gift.MaxAmount
            || input.GiftAmounts?.Any(x => !Enum.IsDefined(x.Key) || x.Value is < Gift.MinAmount or > Gift.MaxAmount) == true)
            throw Problem("DEMO_INPUT_INVALID", "Interval must be 0–60 seconds; gift rate must be 0–1; gift amounts must be 10,000–100,000,000 VND.", ProblemKind.BadRequest);
        await gate.WaitAsync(ct);
        try
        {
            if (Get(weddingId, receptionId).Status is "QUEUED" or "RUNNING")
                throw Problem("DEMO_ALREADY_RUNNING", "A demo job is already queued or running.");
            var reception = await db.Set<WeddingReception>().AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == receptionId && x.WeddingId == weddingId, ct);
            if (reception is null || reception.Status != WeddingReceptionStatus.ACTIVE)
                throw Problem("DEMO_RECEPTION_INVALID", "An active reception is required.");
            var guests = await db.Set<ReceptionInvitation>().Include(x => x.Party).AsNoTracking()
                .Where(x => x.WeddingId == weddingId && x.ArchivedAt == null && x.Party!.ArchivedAt == null)
                .OrderBy(x => x.Id).ToListAsync(ct);
            if (guests.Count == 0 || guests.All(x => string.IsNullOrWhiteSpace(x.InvitationToken ?? x.Party?.InvitationToken)))
                throw Problem("DEMO_GUESTS_INVALID", "Import guests with valid invitation tokens first.");

            var settings = await rsvps.SettingsAsync(weddingId, ct);
            if (reception.RsvpPhase(DateTimeOffset.UtcNow, settings.RsvpDeadline) != "OPEN" || guests.All(x => x.ExpectedPeople < 1))
                throw Problem("DEMO_RSVP_NOT_OPEN", "Reception RSVP must be open and guests must have allocated places.");

            // Validate the selected list in batches, skipping invitations that already have real responses, locks or pending requests.
            var ids = guests.Select(x => x.Id).ToArray();
            var lockedIds = (await db.Set<InvitationRsvpLock>().AsNoTracking()
                .Where(x => x.WeddingId == weddingId && ids.Contains(x.GuestId))
                .Select(x => x.GuestId).ToListAsync(ct)).ToHashSet();
            var pendingIds = (await db.Set<RsvpChangeRequest>().AsNoTracking()
                .Where(x => x.WeddingId == weddingId && ids.Contains(x.GuestId) && x.Status == RsvpChangeRequest.Pending)
                .Select(x => x.GuestId).ToListAsync(ct)).ToHashSet();
            var responses = await db.Set<RsvpResponse>().AsNoTracking()
                .Where(x => x.WeddingId == weddingId && ids.Contains(x.GuestId)).ToDictionaryAsync(x => x.GuestId, ct);

            var giftRows = input.RecordGifts
                ? await db.Set<Gift>().AsNoTracking()
                    .Where(x => x.WeddingId == weddingId && x.GuestId != null && ids.Contains(x.GuestId.Value))
                    .Select(x => new { GuestId = x.GuestId!.Value, IsDemo = x.Message == Marker })
                    .ToListAsync(ct)
                : [];
            var demoGifts = giftRows.Where(x => x.IsDemo).Select(x => x.GuestId).ToHashSet();
            var realGifts = giftRows.Where(x => !x.IsDemo).Select(x => x.GuestId).ToHashSet();

            var unanswered = new List<ReceptionInvitation>();
            var priorDemo = new List<ReceptionInvitation>();
            var skippedProtected = 0;

            foreach (var guest in guests)
            {
                var token = guest.InvitationToken ?? guest.Party?.InvitationToken;
                if (string.IsNullOrWhiteSpace(token) || guest.ExpectedPeople < 1
                    || lockedIds.Contains(guest.Id) || pendingIds.Contains(guest.Id))
                {
                    skippedProtected++;
                    continue;
                }
                if (responses.TryGetValue(guest.Id, out var existing))
                {
                    if (existing.Note != Marker)
                    {
                        skippedProtected++;
                        continue;
                    }
                    priorDemo.Add(guest);
                }
                else
                {
                    unanswered.Add(guest);
                }
            }

            if (unanswered.Count == 0 && priorDemo.Count == 0)
            {
                var noOp = new DemoRsvpProgress(weddingId, receptionId, "COMPLETED", 0, 0, 0, 0,
                    ElapsedMilliseconds: 0, Skipped: skippedProtected);
                progress[(weddingId, receptionId)] = noOp;
                return noOp;
            }

            var manifest = new List<DemoGuest>();
            int declined, maybe, giftTarget, skippedTotal;

            if (unanswered.Count > 0)
            {
                skippedTotal = skippedProtected + priorDemo.Count;
                (declined, maybe) = NonAttendingCounts(unanswered.Count);
                var nonAcceptedSlots = SpreadIndices(unanswered.Count, declined + maybe).OrderBy(x => x)
                    .Select((slot, idx) => (slot, decision: idx % 2 == 0 ? RsvpResponse.Declined : RsvpResponse.Maybe))
                    .ToDictionary(x => x.slot, x => x.decision);
                giftTarget = input.RecordGifts ? (int)Math.Round(unanswered.Count * input.GiftRate, MidpointRounding.AwayFromZero) : 0;
                var giftSlots = SpreadIndices(unanswered.Count, giftTarget, offset: 3);
                var actualGiftTarget = 0;

                for (var i = 0; i < unanswered.Count; i++)
                {
                    var guest = unanswered[i];
                    var decision = nonAcceptedSlots.GetValueOrDefault(i, RsvpResponse.Attending);
                    var partySize = decision switch
                    {
                        RsvpResponse.Declined => 0,
                        RsvpResponse.Maybe => 1,
                        _ => AttendingPartySize(i, guest.ExpectedPeople)
                    };
                    var sendGift = giftSlots.Contains(i) && !realGifts.Contains(guest.Id);
                    if (sendGift) actualGiftTarget++;
                    manifest.Add(new(guest.Id, (guest.InvitationToken ?? guest.Party!.InvitationToken)!, decision, partySize,
                        decision == RsvpResponse.Attending && i % 10 == 0 ? "Ăn chay (dữ liệu demo)" : null,
                        sendGift,
                        input.GiftAmounts?.GetValueOrDefault(guest.Party?.Group ?? GuestGroupKind.OTHER, input.DefaultGiftAmount) ?? input.DefaultGiftAmount,
                        AlreadyResponded: false,
                        AlreadyGifted: demoGifts.Contains(guest.Id)));
                }
                giftTarget = actualGiftTarget;
            }
            else
            {
                // All eligible guests already have demo responses: idempotent rerun (e.g. adding gifts if previously disabled).
                skippedTotal = skippedProtected;
                declined = priorDemo.Count(g => responses[g.Id].Status == RsvpResponse.Declined);
                maybe = priorDemo.Count(g => responses[g.Id].Status == RsvpResponse.Maybe);
                giftTarget = input.RecordGifts ? (int)Math.Round(priorDemo.Count * input.GiftRate, MidpointRounding.AwayFromZero) : 0;
                var giftSlots = SpreadIndices(priorDemo.Count, giftTarget, offset: 3);
                var actualGiftTarget = 0;

                for (var i = 0; i < priorDemo.Count; i++)
                {
                    var guest = priorDemo[i];
                    var existing = responses[guest.Id];
                    var sendGift = input.RecordGifts && (giftSlots.Contains(i) || demoGifts.Contains(guest.Id)) && !realGifts.Contains(guest.Id);
                    if (sendGift) actualGiftTarget++;
                    manifest.Add(new(guest.Id, (guest.InvitationToken ?? guest.Party!.InvitationToken)!, existing.Status,
                        existing.Status == RsvpResponse.Declined ? 0 : Math.Max(1, existing.ConfirmedPartySize),
                        null,
                        sendGift,
                        input.GiftAmounts?.GetValueOrDefault(guest.Party?.Group ?? GuestGroupKind.OTHER, input.DefaultGiftAmount) ?? input.DefaultGiftAmount,
                        AlreadyResponded: true,
                        AlreadyGifted: demoGifts.Contains(guest.Id)));
                }
                giftTarget = actualGiftTarget;
            }

            var status = new DemoRsvpProgress(weddingId, receptionId, "QUEUED", manifest.Count, declined, 0, 0,
                MaybeTarget: maybe, GiftTarget: giftTarget, Skipped: skippedTotal);
            progress[(weddingId, receptionId)] = status;
            if (!queue.Writer.TryWrite(new(weddingId, receptionId, actor, input, manifest.ToArray())))
            {
                progress.TryRemove((weddingId, receptionId), out _);
                throw Problem("DEMO_QUEUE_FULL", "The demo queue is full. Try again later.");
            }
            return status;
        }
        finally { gate.Release(); }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var run in queue.Reader.ReadAllAsync(stoppingToken))
        {
            try { await RunAsync(run, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception e)
            {
                logger.LogWarning("Demo RSVP job failed ({ErrorType}).", e.GetType().Name);
                Set(run, p => p with { Status = "FAILED", ErrorCode = e is ApplicationProblemException problem ? problem.Code : "DEMO_JOB_FAILED" });
            }
        }
    }

    private async Task RunAsync(DemoRun run, CancellationToken ct)
    {
        // Session advisory lock also prevents concurrent jobs from different API instances.
        await using var lockScope = scopes.CreateAsyncScope();
        var connectionString = lockScope.ServiceProvider.GetRequiredService<InviteMeDbContext>().Database.GetConnectionString();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        var lockKey = BitConverter.ToInt64(SHA256.HashData(Encoding.UTF8.GetBytes($"demo-rsvp:{run.WeddingId}:{run.ReceptionId}")), 0);
        await using var command = new NpgsqlCommand("SELECT pg_try_advisory_lock(@key)", connection);
        command.Parameters.AddWithValue("key", lockKey);
        if (await command.ExecuteScalarAsync(ct) is not true)
            throw Problem("DEMO_ALREADY_RUNNING", "Another server is running this wedding's demo.");
        try
        {
            Set(run, p => p with { Status = "RUNNING" });
            var timer = Stopwatch.StartNew();
            Guid? lastGiftId = null;
            var giftLock = new object();
            var rsvpPublishCount = 0;
            var giftPublishCount = 0;
            // Each operation has its own scope/DbContext. Existing wedding row locks still serialize
            // capacity-changing writes, while independent reads and notifications can overlap.
            await Parallel.ForEachAsync(run.Guests.Select((guest, index) => (guest, index)),
                new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, async (item, itemCt) =>
            {
                var guest = item.guest;
                itemCt.ThrowIfCancellationRequested();
                var remaining = TimeSpan.FromSeconds(run.Input.DelaySeconds * item.index) - timer.Elapsed;
                if (remaining > TimeSpan.Zero) await Task.Delay(remaining, itemCt);
                var rsvpOk = false;
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    scope.ServiceProvider.GetRequiredService<ReceptionExecutionContext>().Bind(run.WeddingId, run.ReceptionId);
                    var db = scope.ServiceProvider.GetRequiredService<InviteMeDbContext>();
                    if (!await (from g in db.Set<ReceptionInvitation>()
                        join w in db.Weddings on g.WeddingId equals w.Id
                        join r in db.Set<WeddingReception>() on w.Id equals r.WeddingId
                        where g.Id == guest.Id && g.ArchivedAt == null && g.Party!.ArchivedAt == null && w.Id == run.WeddingId
                            && w.OwnerUserId == run.Actor && w.Status != "DELETING" && r.Id == run.ReceptionId
                            && r.Status == WeddingReceptionStatus.ACTIVE
                        select g.Id).AnyAsync(itemCt))
                        throw Problem("DEMO_TARGET_CHANGED", "Demo owner, reception or guest is no longer active.");

                    if (await db.Set<InvitationRsvpLock>().AsNoTracking().AnyAsync(x => x.WeddingId == run.WeddingId && x.GuestId == guest.Id, itemCt)
                        || await db.Set<RsvpChangeRequest>().AsNoTracking().AnyAsync(x => x.WeddingId == run.WeddingId && x.GuestId == guest.Id && x.Status == RsvpChangeRequest.Pending, itemCt))
                    {
                        Set(run, p => p with { Processed = p.Processed + 1, Skipped = p.Skipped + 1 });
                        return;
                    }

                    if (guest.AlreadyResponded)
                    {
                        var existing = await db.Set<RsvpResponse>().AsNoTracking()
                            .SingleOrDefaultAsync(x => x.WeddingId == run.WeddingId && x.GuestId == guest.Id, itemCt);
                        if (existing is not null && existing.Note != Marker)
                        {
                            Set(run, p => p with { Processed = p.Processed + 1, Skipped = p.Skipped + 1 });
                            return;
                        }
                    }
                    else
                    {
                        var submit = new SubmitRsvp(0, guest.Decision, guest.PartySize, Marker, guest.DietaryNote);
                        await scope.ServiceProvider.GetRequiredService<RequestValidation<SubmitRsvp>>().ValidateAsync(submit, itemCt);
                        try
                        {
                            // Use hub-aware submission scoped to guest.Id so multi-reception party tokens never fail with MULTI_RECEPTION_HUB_REQUIRED.
                            var result = await scope.ServiceProvider.GetRequiredService<IRsvpStore>()
                                .PublicHubSubmitAsync(guest.Token, guest.Id, submit, RsvpWriteMode.Create, itemCt);
                            if (result.Queued)
                            {
                                Set(run, p => p with { Processed = p.Processed + 1, Skipped = p.Skipped + 1 });
                                return;
                            }
                            if (Interlocked.Increment(ref rsvpPublishCount) % 10 == 0)
                            {
                                var publisher = scope.ServiceProvider.GetRequiredService<IPlanningChangePublisher>();
                                await publisher.PublishAsync(run.WeddingId, new("ReceptionDataChanged", run.ReceptionId), itemCt);
                                await publisher.PublishAsync(run.WeddingId, new(RsvpHandler.RsvpChanged, result.Rsvp.GuestId, result.Rsvp.Version), itemCt);
                            }
                        }
                        catch (ApplicationProblemException ex) when (ex.Code == "RSVP_ALREADY_EXISTS")
                        {
                            // A real guest or host submitted a response while the demo was running; keep their response untouched.
                            Set(run, p => p with { Processed = p.Processed + 1, Skipped = p.Skipped + 1 });
                            return;
                        }
                    }

                    rsvpOk = true;
                    var giftAdded = false;
                    if (guest.SendGift)
                    {
                        if (!guest.AlreadyGifted)
                        {
                            if (!await db.Set<Gift>().AsNoTracking().AnyAsync(x => x.WeddingId == run.WeddingId
                                && x.GuestId == guest.Id && x.Message != Marker, itemCt))
                            {
                                var giftInput = new RecordGift(Gift.Cash, guest.Amount, guest.Id, Message: Marker);
                                await new RecordGiftValidator().ValidateAndThrowAsync(giftInput, itemCt);
                                var gift = await scope.ServiceProvider.GetRequiredService<IGiftStore>().RecordAsync(run.WeddingId, giftInput, run.Actor,
                                    GiftKey(run.ReceptionId, guest.Id), itemCt);
                                lock (giftLock) lastGiftId = gift.Id;
                                if (Interlocked.Increment(ref giftPublishCount) % 10 == 0)
                                    await scope.ServiceProvider.GetRequiredService<IPlanningChangePublisher>()
                                        .PublishAsync(run.WeddingId, new(GiftRules.ReceivedEvent, gift.Id), itemCt);
                                giftAdded = true;
                            }
                        }
                        else
                        {
                            giftAdded = true;
                        }
                    }
                    Set(run, p => p with
                    {
                        Processed = p.Processed + 1,
                        RsvpSucceeded = p.RsvpSucceeded + 1,
                        GiftSucceeded = p.GiftSucceeded + (giftAdded ? 1 : 0)
                    });
                }
                catch (OperationCanceledException) when (itemCt.IsCancellationRequested) { throw; }
                catch (Exception e)
                {
                    logger.LogWarning("Demo guest processing failed ({ErrorType}).", e.GetType().Name);
                    var code = e is ApplicationProblemException problem ? problem.Code : "DEMO_GUEST_FAILED";
                    Set(run, p => p with
                    {
                        Failed = p.Failed + 1,
                        RsvpSucceeded = p.RsvpSucceeded + (rsvpOk ? 1 : 0),
                        PartialFailures = p.PartialFailures + (rsvpOk ? 1 : 0),
                        ErrorCode = code
                    });
                }
            });

            await using (var notifyScope = scopes.CreateAsyncScope())
            {
                var publisher = notifyScope.ServiceProvider.GetRequiredService<IPlanningChangePublisher>();
                await publisher.PublishAsync(run.WeddingId, new("ReceptionDataChanged", run.ReceptionId), ct);
                if (rsvpPublishCount > 0)
                    await publisher.PublishAsync(run.WeddingId, new(RsvpHandler.RsvpChanged, run.ReceptionId), ct);
                if (lastGiftId is { } finalGiftId)
                    await publisher.PublishAsync(run.WeddingId, new(GiftRules.ReceivedEvent, finalGiftId), ct);
            }
            Set(run, p => p with { Status = p.Failed == 0 ? "COMPLETED" : "COMPLETED_WITH_ERRORS", ElapsedMilliseconds = timer.ElapsedMilliseconds });
        }
        finally
        {
            await using var release = new NpgsqlCommand("SELECT pg_advisory_unlock(@key)", connection);
            release.Parameters.AddWithValue("key", lockKey);
            await release.ExecuteScalarAsync(CancellationToken.None);
        }
    }

    private void Set(DemoRun run, Func<DemoRsvpProgress, DemoRsvpProgress> update) =>
        progress.AddOrUpdate((run.WeddingId, run.ReceptionId), _ => throw new InvalidOperationException(), (_, prior) => update(prior));

    private static ApplicationProblemException Problem(string code, string message, ProblemKind kind = ProblemKind.Conflict) => new(kind, code, message);
}
