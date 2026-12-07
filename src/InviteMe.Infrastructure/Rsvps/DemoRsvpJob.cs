using FluentValidation;
using System.Diagnostics;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Gifts;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Application.Ports.Gifts;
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

/// <summary>Owner-operated demo runner. Queue/progress are process-local; persisted RSVP markers and gift keys allow safe reruns.</summary>
public sealed class DemoRsvpJob(IServiceScopeFactory scopes,
    ILogger<DemoRsvpJob> logger) : BackgroundService, IDemoRsvpRunner
{
    public const string Marker = "[DEMO_RSVP_V1]";
    private readonly Channel<DemoRun> queue = Channel.CreateBounded<DemoRun>(new BoundedChannelOptions(20)
        { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly ConcurrentDictionary<(Guid, Guid), DemoRsvpProgress> progress = new();
    private readonly SemaphoreSlim gate = new(1, 1);

    public static int DeclinedCount(int total) => NonAttendingCounts(total).Declined;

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
            if (guests.Count == 0 || guests.Any(x => string.IsNullOrWhiteSpace(x.InvitationToken ?? x.Party?.InvitationToken)))
                throw Problem("DEMO_GUESTS_INVALID", "Import guests with valid invitation tokens first.");
            // Validate the selected list in batches, so clicking Run does not issue hundreds of guest GETs.
            var ids = guests.Select(x => x.Id).ToArray();
            var settings = await rsvps.SettingsAsync(weddingId, ct);
            if (reception.RsvpPhase(DateTimeOffset.UtcNow, settings.RsvpDeadline) != "OPEN" || guests.Any(x => x.ExpectedPeople < 1)
                || await db.Set<InvitationRsvpLock>().AnyAsync(x => x.WeddingId == weddingId && ids.Contains(x.GuestId), ct)
                || await db.Set<RsvpChangeRequest>().AnyAsync(x => x.WeddingId == weddingId && ids.Contains(x.GuestId) && x.Status == RsvpChangeRequest.Pending, ct))
                throw Problem("DEMO_RSVP_NOT_OPEN", "All guests must have allocated places and open RSVP without pending requests.");
            var responses = await db.Set<RsvpResponse>().AsNoTracking()
                .Where(x => x.WeddingId == weddingId && ids.Contains(x.GuestId)).ToDictionaryAsync(x => x.GuestId, ct);
            if (responses.Values.Any(x => x.Note != Marker))
                throw Problem("DEMO_REAL_RESPONSE_EXISTS", "A guest already has a non-demo response; it will not be overwritten.");
            if (input.RecordGifts && await db.Set<Gift>().AsNoTracking()
                .AnyAsync(x => x.WeddingId == weddingId && x.GuestId != null && ids.Contains(x.GuestId.Value) && x.Message != Marker, ct))
                throw Problem("DEMO_REAL_GIFT_EXISTS", "A guest already has a non-demo gift; use a fresh demo reception.");
            var existingGifts = input.RecordGifts
                ? (await db.Set<Gift>().AsNoTracking()
                    .Where(x => x.WeddingId == weddingId && x.GuestId != null && ids.Contains(x.GuestId.Value) && x.Message == Marker)
                    .Select(x => x.GuestId!.Value).ToListAsync(ct)).ToHashSet()
                : [];
            var (declined, maybe) = NonAttendingCounts(guests.Count);
            var nonAcceptedSlots = SpreadIndices(guests.Count, declined + maybe).OrderBy(x => x)
                .Select((slot, idx) => (slot, decision: idx % 2 == 0 ? RsvpResponse.Declined : RsvpResponse.Maybe))
                .ToDictionary(x => x.slot, x => x.decision);
            var giftTarget = input.RecordGifts ? (int)Math.Round(guests.Count * input.GiftRate, MidpointRounding.AwayFromZero) : 0;
            var giftSlots = SpreadIndices(guests.Count, giftTarget, offset: 3);
            var manifest = new List<DemoGuest>();
            for (var i = 0; i < guests.Count; i++)
            {
                var guest = guests[i];
                var decision = nonAcceptedSlots.GetValueOrDefault(i, RsvpResponse.Attending);
                if (responses.TryGetValue(guest.Id, out var state) && state.Status != decision)
                    throw Problem("DEMO_MANIFEST_CHANGED", "The guest list or demo response changed; use a fresh demo reception.");
                var partySize = decision switch
                {
                    RsvpResponse.Declined => 0,
                    RsvpResponse.Maybe => 1,
                    _ => i % 3 == 0 ? Math.Min(2, guest.ExpectedPeople) : 1
                };
                manifest.Add(new(guest.Id, (guest.InvitationToken ?? guest.Party!.InvitationToken)!, decision, partySize,
                    decision == RsvpResponse.Attending && i % 10 == 0 ? "Ăn chay (dữ liệu demo)" : null,
                    giftSlots.Contains(i),
                    input.GiftAmounts?.GetValueOrDefault(guest.Party?.Group ?? GuestGroupKind.OTHER, input.DefaultGiftAmount) ?? input.DefaultGiftAmount,
                    responses.ContainsKey(guest.Id),
                    existingGifts.Contains(guest.Id)));
            }
            var status = new DemoRsvpProgress(weddingId, receptionId, "QUEUED", guests.Count, declined, 0, 0,
                MaybeTarget: maybe, GiftTarget: giftTarget);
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

    private static void CheckState(RsvpDto state)
    {
        if (state.Locked || state.PendingRequest is not null || state.MaxPeople < 1)
            throw Problem("DEMO_RSVP_NOT_OPEN", "All guests must have allocated places and open RSVP without pending requests.");
        if (state.RsvpId is not null && state.Note != Marker)
            throw Problem("DEMO_REAL_RESPONSE_EXISTS", "A guest already has a non-demo response; it will not be overwritten.");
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
                    var handler = scope.ServiceProvider.GetRequiredService<RsvpHandler>();
                    if (guest.AlreadyResponded)
                    {
                        var state = await handler.PublicGetAsync(guest.Token, itemCt);
                        CheckState(state);
                        if (state.Status != guest.Decision)
                            throw Problem("DEMO_RESPONSE_CHANGED", "The response changed after the demo was queued.");
                    }
                    else
                    {
                        // Create mode with version 0 rejects a response made after preflight; it never overwrites it.
                        var result = await handler.PublicCreateAsync(guest.Token,
                            new(0, guest.Decision, guest.PartySize, Marker, guest.DietaryNote), itemCt);
                        if (result.Queued) throw Problem("DEMO_RESPONSE_QUEUED", "RSVP changed while the job was running; a host must review it.");
                    }
                    rsvpOk = true;
                    var giftAdded = false;
                    if (guest.SendGift)
                    {
                        if (!guest.AlreadyGifted)
                        {
                            if (await db.Set<Gift>().AsNoTracking().AnyAsync(x => x.WeddingId == run.WeddingId
                                && x.GuestId == guest.Id && x.Message != Marker, itemCt))
                                throw Problem("DEMO_REAL_GIFT_EXISTS", "A non-demo gift was recorded after the job was queued.");
                            var input = new RecordGift(Gift.Cash, guest.Amount, guest.Id, Message: Marker);
                            await new RecordGiftValidator().ValidateAndThrowAsync(input, itemCt);
                            var gift = await scope.ServiceProvider.GetRequiredService<IGiftStore>().RecordAsync(run.WeddingId, input, run.Actor,
                                GiftKey(run.ReceptionId, guest.Id), itemCt);
                            lock (giftLock) lastGiftId = gift.Id;
                            if (Interlocked.Increment(ref giftPublishCount) % 10 == 0)
                                await scope.ServiceProvider.GetRequiredService<IPlanningChangePublisher>()
                                    .PublishAsync(run.WeddingId, new(GiftRules.ReceivedEvent, gift.Id), itemCt);
                        }
                        giftAdded = true;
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
            if (lastGiftId is { } finalGiftId)
            {
                await using var notifyScope = scopes.CreateAsyncScope();
                await notifyScope.ServiceProvider.GetRequiredService<IPlanningChangePublisher>()
                    .PublishAsync(run.WeddingId, new(GiftRules.ReceivedEvent, finalGiftId), ct);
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
