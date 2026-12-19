using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using InviteMe.Application.Common.Behaviors;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Application.Ports.Rsvps;
using InviteMe.Domain.Audit;
using InviteMe.Domain.CheckIn;
using InviteMe.Domain.Common;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.Weddings;
using InviteMe.Infrastructure.Persistence;
using InviteMe.Infrastructure.Persistence.Adapters;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace InviteMe.Infrastructure.Rsvps;

internal abstract record DemoWorkItem(Guid WeddingId, Guid ReceptionId, Guid Actor);

internal sealed record DemoRsvpGuest(
    Guid Id,
    string Token,
    string Decision,
    int PartySize,
    string? DietaryNote,
    bool AlreadyResponded);

internal sealed record DemoRsvpRun(
    Guid WeddingId,
    Guid ReceptionId,
    Guid Actor,
    StartDemoRsvp Input,
    DemoRsvpGuest[] Guests) : DemoWorkItem(WeddingId, ReceptionId, Actor);

/// <summary>Owner-operated demo runner for RSVP, Gifts, and Check-in. Queue and progress are process-local; real guest data is never overwritten or deleted.</summary>
public sealed partial class DemoRsvpJob(
    IServiceScopeFactory scopes,
    ILogger<DemoRsvpJob> logger) : BackgroundService, IDemoRsvpRunner, IDemoGiftRunner, IDemoCheckInRunner
{
    public const string Marker = DemoMarkers.Rsvp;

    private readonly Channel<DemoWorkItem> queue = Channel.CreateBounded<DemoWorkItem>(
        new BoundedChannelOptions(40)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait
        });

    private readonly ConcurrentDictionary<(Guid, Guid), DemoRsvpProgress> rsvpProgress = new();
    private readonly ConcurrentDictionary<(Guid, Guid), DemoGiftProgress> giftProgress = new();
    private readonly ConcurrentDictionary<(Guid, Guid), DemoCheckInProgress> checkInProgress = new();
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

    public static string GiftKey(Guid receptionId, Guid guestId) => $"demo-gift-v1:{receptionId:N}:{guestId:N}";

    public static long LockKey(string kind, Guid weddingId, Guid receptionId) =>
        BitConverter.ToInt64(SHA256.HashData(Encoding.UTF8.GetBytes($"demo:{kind}:{weddingId}:{receptionId}")), 0);

    public DemoRsvpProgress Get(Guid weddingId, Guid receptionId) =>
        rsvpProgress.GetValueOrDefault((weddingId, receptionId))
        ?? new(weddingId, receptionId, "NOT_STARTED", 0, 0, 0, 0);

    public DemoGiftProgress GetGifts(Guid weddingId, Guid receptionId) =>
        giftProgress.GetValueOrDefault((weddingId, receptionId))
        ?? new(weddingId, receptionId, "NOT_STARTED", 0, 0, 0, 0, 0);

    public DemoCheckInProgress GetCheckIn(Guid weddingId, Guid receptionId) =>
        checkInProgress.GetValueOrDefault((weddingId, receptionId))
        ?? new(weddingId, receptionId, "NOT_STARTED", 0, 0, 0, 0);

    async Task<DemoRsvpProgress> IDemoRsvpRunner.StartAsOwnerAsync(
        Guid weddingId,
        Guid receptionId,
        Guid? userId,
        StartDemoRsvp input,
        CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ReceptionExecutionContext>().Bind(weddingId, receptionId);
        var db = scope.ServiceProvider.GetRequiredService<InviteMeDbContext>();
        await RequireOwnerAsync(db, userId, weddingId, ct);
        var rsvps = scope.ServiceProvider.GetRequiredService<RsvpHandler>();
        return await StartAsync(weddingId, receptionId, userId!.Value, input, db, rsvps, ct);
    }

    async Task<DemoRsvpProgress> IDemoRsvpRunner.GetAsOwnerAsync(
        Guid weddingId,
        Guid receptionId,
        Guid? userId,
        CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<InviteMeDbContext>();
        await RequireOwnerAsync(db, userId, weddingId, ct);
        await RequireActiveReceptionAsync(db, weddingId, receptionId, ct);
        return Get(weddingId, receptionId);
    }

    async Task<DemoRsvpProgress> IDemoRsvpRunner.ResetAsOwnerAsync(
        Guid weddingId,
        Guid receptionId,
        Guid? userId,
        CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ReceptionExecutionContext>().Bind(weddingId, receptionId);
        var db = scope.ServiceProvider.GetRequiredService<InviteMeDbContext>();
        await RequireOwnerAsync(db, userId, weddingId, ct);

        await gate.WaitAsync(ct);
        try
        {
            if (Get(weddingId, receptionId).Status is "QUEUED" or "RUNNING"
                || GetCheckIn(weddingId, receptionId).Status is "QUEUED" or "RUNNING")
                throw Problem("DEMO_ALREADY_RUNNING", "Cannot reset demo RSVP data while a demo RSVP or check-in job is queued or running.");

            await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
            await connection.OpenAsync(ct);
            var rsvpLockKey = LockKey("rsvp", weddingId, receptionId);
            var checkInLockKey = LockKey("checkin", weddingId, receptionId);

            if (!await TryAdvisoryLockAsync(connection, rsvpLockKey, ct))
                throw Problem("DEMO_ALREADY_RUNNING", "Another server is running this reception's demo RSVP.");

            try
            {
                if (!await TryAdvisoryLockAsync(connection, checkInLockKey, ct))
                    throw Problem("DEMO_ALREADY_RUNNING", "Another server is running this reception's demo check-in.");

                try
                {
                    await RequireActiveReceptionAsync(db, weddingId, receptionId, ct);

                    var removedRsvps = 0;
                    var removedDemoCheckIns = 0;
                    await using (var tx = await db.Database.BeginTransactionAsync(ct))
                    {
                        _ = await db.Weddings.FromSqlInterpolated($"SELECT * FROM inviteme.weddings WHERE id={weddingId} FOR UPDATE")
                            .SingleOrDefaultAsync(ct);

                        var invitations = await db.Set<ReceptionInvitation>().Include(x => x.Party)
                            .Where(x => x.WeddingId == weddingId && x.ArchivedAt == null)
                            .ToListAsync(ct);
                        var invIds = invitations.Select(x => x.Id).ToArray();
                        var leaderByInvId = invitations.ToDictionary(x => x.Id, x => x.Party?.LeaderGuestId);

                        var realCheckedInInvIds = invIds.Length == 0
                            ? []
                            : (await db.Set<GuestCheckIn>().AsNoTracking()
                                .Where(x => x.WeddingId == weddingId && invIds.Contains(x.GuestId)
                                    && (x.ExceptionReason == null || x.ExceptionReason != DemoMarkers.CheckIn))
                                .Select(x => x.GuestId)
                                .Distinct()
                                .ToListAsync(ct)).ToHashSet();

                        var demoRsvps = invIds.Length == 0
                            ? []
                            : await db.Set<RsvpResponse>().AsNoTracking()
                                .Where(x => x.WeddingId == weddingId && invIds.Contains(x.GuestId)
                                    && !realCheckedInInvIds.Contains(x.GuestId) && x.Note == DemoMarkers.Rsvp)
                                .Select(x => new { x.Id, x.GuestId })
                                .ToListAsync(ct);

                        if (demoRsvps.Count > 0)
                        {
                            var demoInvIds = demoRsvps.Select(x => x.GuestId).ToArray();
                            var demoRsvpIds = demoRsvps.Select(x => x.Id).ToArray();

                            removedDemoCheckIns = await db.Set<GuestCheckIn>()
                                .Where(c => c.WeddingId == weddingId
                                    && demoInvIds.Contains(c.GuestId)
                                    && c.ExceptionReason == DemoMarkers.CheckIn)
                                .ExecuteDeleteAsync(ct);

                            var demoSlots = await db.Set<InvitationSlot>()
                                .Where(s => demoInvIds.Contains(s.InvitationId) && s.ArchivedAt == null)
                                .ToListAsync(ct);
                            var demoSlotIds = demoSlots.Select(s => s.Id).ToArray();

                            if (demoSlotIds.Length > 0)
                            {
                                await db.Set<SlotDietaryNote>()
                                    .Where(n => demoSlotIds.Contains(n.ParticipantId) && n.Note == DemoMarkers.DietaryNote)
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

                        if (removedRsvps > 0 || removedDemoCheckIns > 0)
                        {
                            db.AuditLogs.Add(AuditLog.ForEntity(
                                weddingId,
                                "wedding_receptions",
                                receptionId,
                                "DEMO_RSVP_RESET",
                                userId,
                                metadata: JsonSerializer.Serialize(new { removedRsvps, removedDemoCheckIns })));
                            await db.SaveChangesAsync(ct);
                        }

                        await tx.CommitAsync(ct);
                    }

                    rsvpProgress.TryRemove((weddingId, receptionId), out _);
                    if (removedDemoCheckIns > 0)
                        checkInProgress.TryRemove((weddingId, receptionId), out _);

                    var publisher = scope.ServiceProvider.GetRequiredService<IPlanningChangePublisher>();
                    await publisher.PublishAsync(weddingId, new("ReceptionDataChanged", receptionId), ct);
                    if (removedRsvps > 0)
                        await publisher.PublishAsync(weddingId, new(RsvpHandler.RsvpChanged, receptionId), ct);
                    if (removedDemoCheckIns > 0)
                        await publisher.PublishAsync(weddingId, new("GuestCheckInVoided", receptionId), ct);

                    return Get(weddingId, receptionId);
                }
                finally
                {
                    await AdvisoryUnlockAsync(connection, checkInLockKey);
                }
            }
            finally
            {
                await AdvisoryUnlockAsync(connection, rsvpLockKey);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<DemoRsvpProgress> StartAsync(
        Guid weddingId,
        Guid receptionId,
        Guid actor,
        StartDemoRsvp input,
        InviteMeDbContext db,
        RsvpHandler rsvps,
        CancellationToken ct)
    {
        if (input is null || !double.IsFinite(input.DelaySeconds) || input.DelaySeconds is < 0 or > 60)
            throw Problem("DEMO_INPUT_INVALID", "Interval must be 0–60 seconds.", ProblemKind.BadRequest);

        await gate.WaitAsync(ct);
        try
        {
            if (Get(weddingId, receptionId).Status is "QUEUED" or "RUNNING")
                throw Problem("DEMO_ALREADY_RUNNING", "A demo RSVP job is already queued or running.");

            var reception = await db.Set<WeddingReception>().AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == receptionId && x.WeddingId == weddingId, ct);
            if (reception is null || reception.Status != WeddingReceptionStatus.ACTIVE)
                throw Problem("DEMO_RECEPTION_INVALID", "An active reception is required.");

            var guests = await db.Set<ReceptionInvitation>().Include(x => x.Party).AsNoTracking()
                .Where(x => x.WeddingId == weddingId && x.ArchivedAt == null && x.Party!.ArchivedAt == null)
                .OrderBy(x => x.Id)
                .ToListAsync(ct);
            var ids = guests.Select(x => x.Id).ToArray();
            var legacyTokens = ids.Length == 0
                ? new Dictionary<Guid, string>()
                : (await db.Set<LegacyPartyInvitationLink>().AsNoTracking()
                    .Where(x => x.WeddingId == weddingId && ids.Contains(x.ReceptionInvitationId))
                    .OrderBy(x => x.CreatedAt)
                    .ToListAsync(ct))
                .GroupBy(x => x.ReceptionInvitationId)
                .ToDictionary(g => g.Key, g => g.First().Token);
            string? ResolveToken(ReceptionInvitation x) =>
                x.InvitationToken ?? x.Party?.InvitationToken ?? legacyTokens.GetValueOrDefault(x.Id);

            if (guests.Count == 0 || guests.All(x => string.IsNullOrWhiteSpace(ResolveToken(x))))
                throw Problem("DEMO_GUESTS_INVALID", "Import guests with valid invitation tokens first.");

            var settings = await rsvps.SettingsAsync(weddingId, ct);
            if (reception.RsvpPhase(DateTimeOffset.UtcNow, settings.RsvpDeadline) != "OPEN" || guests.All(x => x.ExpectedPeople < 1))
                throw Problem("DEMO_RSVP_NOT_OPEN", "Reception RSVP must be open and guests must have allocated places.");

            var lockedIds = (await db.Set<InvitationRsvpLock>().AsNoTracking()
                .Where(x => x.WeddingId == weddingId && ids.Contains(x.GuestId))
                .Select(x => x.GuestId)
                .ToListAsync(ct)).ToHashSet();
            var pendingIds = (await db.Set<RsvpChangeRequest>().AsNoTracking()
                .Where(x => x.WeddingId == weddingId && ids.Contains(x.GuestId) && x.Status == RsvpChangeRequest.Pending)
                .Select(x => x.GuestId)
                .ToListAsync(ct)).ToHashSet();
            var realCheckInIds = (await db.Set<GuestCheckIn>().AsNoTracking()
                .Where(x => x.WeddingId == weddingId && ids.Contains(x.GuestId)
                    && (x.ExceptionReason == null || x.ExceptionReason != DemoMarkers.CheckIn))
                .Select(x => x.GuestId)
                .Distinct()
                .ToListAsync(ct)).ToHashSet();
            var responses = await db.Set<RsvpResponse>().AsNoTracking()
                .Where(x => x.WeddingId == weddingId && ids.Contains(x.GuestId))
                .ToDictionaryAsync(x => x.GuestId, ct);

            var unanswered = new List<ReceptionInvitation>();
            var priorDemo = new List<ReceptionInvitation>();
            var skippedProtected = 0;

            foreach (var guest in guests)
            {
                var token = ResolveToken(guest);
                if (string.IsNullOrWhiteSpace(token)
                    || guest.ExpectedPeople < 1
                    || lockedIds.Contains(guest.Id)
                    || pendingIds.Contains(guest.Id)
                    || realCheckInIds.Contains(guest.Id))
                {
                    skippedProtected++;
                    continue;
                }

                if (responses.TryGetValue(guest.Id, out var existing))
                {
                    if (existing.Note != DemoMarkers.Rsvp)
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
                var noOp = new DemoRsvpProgress(
                    weddingId,
                    receptionId,
                    "COMPLETED",
                    0,
                    0,
                    0,
                    0,
                    ElapsedMilliseconds: 0,
                    Skipped: skippedProtected);
                rsvpProgress[(weddingId, receptionId)] = noOp;
                return noOp;
            }

            var manifest = new List<DemoRsvpGuest>();
            int declined, maybe, skippedTotal;

            if (unanswered.Count > 0)
            {
                skippedTotal = skippedProtected + priorDemo.Count;
                (declined, maybe) = NonAttendingCounts(unanswered.Count);
                var nonAcceptedSlots = SpreadIndices(unanswered.Count, declined + maybe)
                    .OrderBy(x => x)
                    .Select((slot, idx) => (slot, decision: idx % 2 == 0 ? RsvpResponse.Declined : RsvpResponse.Maybe))
                    .ToDictionary(x => x.slot, x => x.decision);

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
                    manifest.Add(new(
                        guest.Id,
                        ResolveToken(guest)!,
                        decision,
                        partySize,
                        decision == RsvpResponse.Attending && i % 10 == 0 ? DemoMarkers.DietaryNote : null,
                        AlreadyResponded: false));
                }
            }
            else
            {
                skippedTotal = skippedProtected;
                declined = priorDemo.Count(g => responses[g.Id].Status == RsvpResponse.Declined);
                maybe = priorDemo.Count(g => responses[g.Id].Status == RsvpResponse.Maybe);

                for (var i = 0; i < priorDemo.Count; i++)
                {
                    var guest = priorDemo[i];
                    var existing = responses[guest.Id];
                    manifest.Add(new(
                        guest.Id,
                        ResolveToken(guest)!,
                        existing.Status,
                        existing.Status == RsvpResponse.Declined ? 0 : Math.Max(1, existing.ConfirmedPartySize),
                        null,
                        AlreadyResponded: true));
                }
            }

            var status = new DemoRsvpProgress(
                weddingId,
                receptionId,
                "QUEUED",
                manifest.Count,
                declined,
                0,
                0,
                MaybeTarget: maybe,
                Skipped: skippedTotal);
            rsvpProgress[(weddingId, receptionId)] = status;
            if (!queue.Writer.TryWrite(new DemoRsvpRun(weddingId, receptionId, actor, input, manifest.ToArray())))
            {
                rsvpProgress.TryRemove((weddingId, receptionId), out _);
                throw Problem("DEMO_QUEUE_FULL", "The demo queue is full. Try again later.");
            }
            return status;
        }
        finally
        {
            gate.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var work in queue.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                switch (work)
                {
                    case DemoRsvpRun rsvpRun:
                        await RunRsvpAsync(rsvpRun, stoppingToken);
                        break;
                    case DemoGiftRun giftRun:
                        await RunGiftsAsync(giftRun, stoppingToken);
                        break;
                    case DemoCheckInRun checkInRun:
                        await RunCheckInAsync(checkInRun, stoppingToken);
                        break;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                logger.LogWarning("Demo job failed ({Kind}, {ErrorType}).", work.GetType().Name, e.GetType().Name);
                var code = e is ApplicationProblemException problem ? problem.Code : "DEMO_JOB_FAILED";
                switch (work)
                {
                    case DemoRsvpRun rsvpRun:
                        SetRsvp(rsvpRun, p => p with { Status = "FAILED", ErrorCode = code });
                        break;
                    case DemoGiftRun giftRun:
                        SetGifts(giftRun, p => p with { Status = "FAILED", ErrorCode = code });
                        break;
                    case DemoCheckInRun checkInRun:
                        SetCheckIn(checkInRun, p => p with { Status = "FAILED", ErrorCode = code });
                        break;
                }
            }
        }
    }

    private async Task RunRsvpAsync(DemoRsvpRun run, CancellationToken ct)
    {
        await using var lockScope = scopes.CreateAsyncScope();
        var connectionString = lockScope.ServiceProvider.GetRequiredService<InviteMeDbContext>().Database.GetConnectionString();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        var lockKey = LockKey("rsvp", run.WeddingId, run.ReceptionId);
        if (!await TryAdvisoryLockAsync(connection, lockKey, ct))
            throw Problem("DEMO_ALREADY_RUNNING", "Another server is running this reception's demo RSVP.");

        try
        {
            SetRsvp(run, p => p with { Status = "RUNNING" });
            var timer = Stopwatch.StartNew();
            var rsvpPublishCount = 0;
            var prunedDemoCheckIns = 0;

            await Parallel.ForEachAsync(
                run.Guests.Select((guest, index) => (guest, index)),
                new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
                async (item, itemCt) =>
                {
                    var guest = item.guest;
                    itemCt.ThrowIfCancellationRequested();
                    var remaining = TimeSpan.FromSeconds(run.Input.DelaySeconds * item.index) - timer.Elapsed;
                    if (remaining > TimeSpan.Zero)
                        await Task.Delay(remaining, itemCt);

                    try
                    {
                        await using var scope = scopes.CreateAsyncScope();
                        scope.ServiceProvider.GetRequiredService<ReceptionExecutionContext>().Bind(run.WeddingId, run.ReceptionId);
                        var db = scope.ServiceProvider.GetRequiredService<InviteMeDbContext>();

                        await EnsureActiveTargetAsync(db, run.WeddingId, run.ReceptionId, run.Actor, guest.Id, itemCt);

                        if (await db.Set<InvitationRsvpLock>().AsNoTracking()
                                .AnyAsync(x => x.WeddingId == run.WeddingId && x.GuestId == guest.Id, itemCt)
                            || await db.Set<RsvpChangeRequest>().AsNoTracking()
                                .AnyAsync(x => x.WeddingId == run.WeddingId && x.GuestId == guest.Id && x.Status == RsvpChangeRequest.Pending, itemCt)
                            || await db.Set<GuestCheckIn>().AsNoTracking()
                                .AnyAsync(x => x.WeddingId == run.WeddingId && x.GuestId == guest.Id
                                    && (x.ExceptionReason == null || x.ExceptionReason != DemoMarkers.CheckIn), itemCt))
                        {
                            SetRsvp(run, p => p with { Processed = p.Processed + 1, Skipped = p.Skipped + 1 });
                            return;
                        }

                        string effectiveStatus;
                        if (guest.AlreadyResponded)
                        {
                            var existing = await db.Set<RsvpResponse>().AsNoTracking()
                                .SingleOrDefaultAsync(x => x.WeddingId == run.WeddingId && x.GuestId == guest.Id, itemCt);
                            if (existing is not null && existing.Note != DemoMarkers.Rsvp)
                            {
                                SetRsvp(run, p => p with { Processed = p.Processed + 1, Skipped = p.Skipped + 1 });
                                return;
                            }
                            effectiveStatus = existing?.Status ?? guest.Decision;
                        }
                        else
                        {
                            var submit = new SubmitRsvp(0, guest.Decision, guest.PartySize, DemoMarkers.Rsvp, guest.DietaryNote);
                            await scope.ServiceProvider.GetRequiredService<RequestValidation<SubmitRsvp>>().ValidateAsync(submit, itemCt);
                            try
                            {
                                var result = await scope.ServiceProvider.GetRequiredService<IRsvpStore>()
                                    .PublicHubSubmitAsync(guest.Token, guest.Id, submit, RsvpWriteMode.Create, itemCt);
                                if (result.Queued)
                                {
                                    SetRsvp(run, p => p with { Processed = p.Processed + 1, Skipped = p.Skipped + 1 });
                                    return;
                                }
                                effectiveStatus = result.Rsvp.Status;
                                if (Interlocked.Increment(ref rsvpPublishCount) % 10 == 0)
                                {
                                    var publisher = scope.ServiceProvider.GetRequiredService<IPlanningChangePublisher>();
                                    await publisher.PublishAsync(run.WeddingId, new("ReceptionDataChanged", run.ReceptionId), itemCt);
                                    await publisher.PublishAsync(run.WeddingId, new(RsvpHandler.RsvpChanged, result.Rsvp.GuestId, result.Rsvp.Version), itemCt);
                                }
                            }
                            catch (ApplicationProblemException ex) when (ex.Code == "RSVP_ALREADY_EXISTS")
                            {
                                SetRsvp(run, p => p with { Processed = p.Processed + 1, Skipped = p.Skipped + 1 });
                                return;
                            }
                        }

                        var pruned = await ReconcileDemoCheckInsAfterRsvpAsync(db, run.WeddingId, guest.Id, effectiveStatus, itemCt);
                        if (pruned > 0)
                            Interlocked.Add(ref prunedDemoCheckIns, pruned);

                        SetRsvp(run, p => p with
                        {
                            Processed = p.Processed + 1,
                            RsvpSucceeded = p.RsvpSucceeded + 1
                        });
                    }
                    catch (OperationCanceledException) when (itemCt.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception e)
                    {
                        logger.LogWarning("Demo RSVP guest processing failed ({ErrorType}).", e.GetType().Name);
                        var code = e is ApplicationProblemException problem ? problem.Code : "DEMO_GUEST_FAILED";
                        SetRsvp(run, p => p with
                        {
                            Failed = p.Failed + 1,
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
                if (prunedDemoCheckIns > 0)
                    await publisher.PublishAsync(run.WeddingId, new("GuestCheckInVoided", run.ReceptionId), ct);
            }

            SetRsvp(run, p => p with
            {
                Status = p.Failed == 0 ? "COMPLETED" : "COMPLETED_WITH_ERRORS",
                ElapsedMilliseconds = timer.ElapsedMilliseconds
            });
        }
        finally
        {
            await AdvisoryUnlockAsync(connection, lockKey);
        }
    }

    private static async Task<int> ReconcileDemoCheckInsAfterRsvpAsync(
        InviteMeDbContext db,
        Guid weddingId,
        Guid guestId,
        string rsvpStatus,
        CancellationToken ct)
    {
        var demoCheckIns = await db.Set<GuestCheckIn>().AsNoTracking()
            .Where(c => c.WeddingId == weddingId && c.GuestId == guestId && c.ExceptionReason == DemoMarkers.CheckIn)
            .Select(c => new { c.Id, c.PlaceId, c.ParticipantId, c.OriginalRsvpStatus, c.CheckInMethod })
            .ToListAsync(ct);
        if (demoCheckIns.Count == 0)
            return 0;

        var policy = (await ReceptionPolicyPersistence.Read(db, weddingId, ct)).RsvpCheckInPolicy;
        if (rsvpStatus == RsvpResponse.Declined
            || (rsvpStatus != RsvpResponse.Attending && policy == WeddingRsvpSettings.CheckInRequired))
        {
            return await db.Set<GuestCheckIn>()
                .Where(c => c.WeddingId == weddingId && c.GuestId == guestId && c.ExceptionReason == DemoMarkers.CheckIn)
                .ExecuteDeleteAsync(ct);
        }

        var expectedAttendance = rsvpStatus == RsvpResponse.Attending ? RsvpResponse.Attending : RsvpResponse.Maybe;
        var validSlots = await (from place in db.Set<InvitationSlot>().AsNoTracking()
                                where place.InvitationId == guestId && place.ArchivedAt == null && place.ParticipantId != null
                                join participant in db.Set<InvitationSlot>().AsNoTracking()
                                    on place.ParticipantId equals (Guid?)participant.Id
                                where participant.ArchivedAt == null && participant.AttendanceStatus == expectedAttendance
                                select new { place.Id, place.ParticipantId })
            .ToDictionaryAsync(x => x.Id, x => x.ParticipantId, ct);

        var invalidIds = demoCheckIns
            .Where(c => !validSlots.ContainsKey(c.PlaceId))
            .Select(c => c.Id)
            .ToArray();

        var removed = 0;
        if (invalidIds.Length > 0)
        {
            removed = await db.Set<GuestCheckIn>()
                .Where(c => invalidIds.Contains(c.Id) && c.ExceptionReason == DemoMarkers.CheckIn)
                .ExecuteDeleteAsync(ct);
        }

        var expectedMethod = rsvpStatus == RsvpResponse.Attending ? CheckInMethod.Normal : CheckInMethod.CounterVerified;
        foreach (var keep in demoCheckIns.Where(c => validSlots.ContainsKey(c.PlaceId)))
        {
            var liveParticipantId = validSlots[keep.PlaceId];
            if (keep.ParticipantId != liveParticipantId
                || keep.OriginalRsvpStatus != rsvpStatus
                || keep.CheckInMethod != expectedMethod)
            {
                await db.Set<GuestCheckIn>()
                    .Where(c => c.Id == keep.Id && c.ExceptionReason == DemoMarkers.CheckIn)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(c => c.ParticipantId, liveParticipantId)
                        .SetProperty(c => c.OriginalRsvpStatus, rsvpStatus)
                        .SetProperty(c => c.CheckInMethod, expectedMethod), ct);
            }
        }

        return removed;
    }

    private static async Task RequireOwnerAsync(InviteMeDbContext db, Guid? userId, Guid weddingId, CancellationToken ct)
    {
        if (userId is null || !await db.Weddings.AnyAsync(x => x.Id == weddingId && x.OwnerUserId == userId && x.Status != "DELETING", ct))
            throw new ApplicationProblemException(ProblemKind.Forbidden, "DEMO_OWNER_REQUIRED", "Only the wedding owner can run or inspect this demo.");
    }

    private static async Task RequireActiveReceptionAsync(InviteMeDbContext db, Guid weddingId, Guid receptionId, CancellationToken ct)
    {
        if (!await db.Set<WeddingReception>().AsNoTracking()
            .AnyAsync(x => x.Id == receptionId && x.WeddingId == weddingId && x.Status == WeddingReceptionStatus.ACTIVE, ct))
            throw Problem("DEMO_RECEPTION_INVALID", "An active reception is required.");
    }

    private static async Task EnsureActiveTargetAsync(
        InviteMeDbContext db,
        Guid weddingId,
        Guid receptionId,
        Guid actor,
        Guid guestId,
        CancellationToken ct)
    {
        if (!await (from g in db.Set<ReceptionInvitation>()
                    join w in db.Weddings on g.WeddingId equals w.Id
                    join r in db.Set<WeddingReception>() on w.Id equals r.WeddingId
                    where g.Id == guestId && g.ArchivedAt == null && g.Party!.ArchivedAt == null && w.Id == weddingId
                        && w.OwnerUserId == actor && w.Status != "DELETING" && r.Id == receptionId
                        && r.Status == WeddingReceptionStatus.ACTIVE
                    select g.Id).AnyAsync(ct))
            throw Problem("DEMO_TARGET_CHANGED", "Demo owner, reception or guest is no longer active.");
    }

    private static async Task<bool> TryAdvisoryLockAsync(NpgsqlConnection connection, long key, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT pg_try_advisory_lock(@key)", connection);
        cmd.Parameters.AddWithValue("key", key);
        return await cmd.ExecuteScalarAsync(ct) is true;
    }

    private static async Task AdvisoryUnlockAsync(NpgsqlConnection connection, long key)
    {
        await using var cmd = new NpgsqlCommand("SELECT pg_advisory_unlock(@key)", connection);
        cmd.Parameters.AddWithValue("key", key);
        await cmd.ExecuteScalarAsync(CancellationToken.None);
    }

    private void SetRsvp(DemoRsvpRun run, Func<DemoRsvpProgress, DemoRsvpProgress> update) =>
        rsvpProgress.AddOrUpdate((run.WeddingId, run.ReceptionId), _ => throw new InvalidOperationException(), (_, prior) => update(prior));

    private void SetGifts(DemoGiftRun run, Func<DemoGiftProgress, DemoGiftProgress> update) =>
        giftProgress.AddOrUpdate((run.WeddingId, run.ReceptionId), _ => throw new InvalidOperationException(), (_, prior) => update(prior));

    private void SetCheckIn(DemoCheckInRun run, Func<DemoCheckInProgress, DemoCheckInProgress> update) =>
        checkInProgress.AddOrUpdate((run.WeddingId, run.ReceptionId), _ => throw new InvalidOperationException(), (_, prior) => update(prior));

    private static ApplicationProblemException Problem(string code, string message, ProblemKind kind = ProblemKind.Conflict) =>
        new(kind, code, message);
}
