using System.Diagnostics;
using System.Text.Json;
using FluentValidation;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Gifts;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Application.Ports.Gifts;
using InviteMe.Domain.Audit;
using InviteMe.Domain.Common;
using InviteMe.Domain.Gifts;
using InviteMe.Domain.Guests;
using InviteMe.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace InviteMe.Infrastructure.Rsvps;

internal sealed record DemoGiftGuest(Guid Id, Guid PartyId, long Amount, bool AlreadyGifted);

internal sealed record DemoGiftRun(
    Guid WeddingId,
    Guid ReceptionId,
    Guid Actor,
    StartDemoGifts Input,
    DemoGiftGuest[] Guests) : DemoWorkItem(WeddingId, ReceptionId, Actor);

public sealed partial class DemoRsvpJob
{
    async Task<DemoGiftProgress> IDemoGiftRunner.StartAsOwnerAsync(
        Guid weddingId,
        Guid receptionId,
        Guid? userId,
        StartDemoGifts input,
        CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ReceptionExecutionContext>().Bind(weddingId, receptionId);
        var db = scope.ServiceProvider.GetRequiredService<InviteMeDbContext>();
        await RequireOwnerAsync(db, userId, weddingId, ct);
        return await StartGiftsAsync(weddingId, receptionId, userId!.Value, input, db, ct);
    }

    async Task<DemoGiftProgress> IDemoGiftRunner.GetAsOwnerAsync(
        Guid weddingId,
        Guid receptionId,
        Guid? userId,
        CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<InviteMeDbContext>();
        await RequireOwnerAsync(db, userId, weddingId, ct);
        await RequireActiveReceptionAsync(db, weddingId, receptionId, ct);
        return GetGifts(weddingId, receptionId);
    }

    async Task<DemoGiftProgress> IDemoGiftRunner.ResetAsOwnerAsync(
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
            if (GetGifts(weddingId, receptionId).Status is "QUEUED" or "RUNNING")
                throw Problem("DEMO_ALREADY_RUNNING", "Cannot reset demo gifts while a demo gifts job is queued or running.");

            await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
            await connection.OpenAsync(ct);
            var lockKey = LockKey("gifts", weddingId, receptionId);
            if (!await TryAdvisoryLockAsync(connection, lockKey, ct))
                throw Problem("DEMO_ALREADY_RUNNING", "Another server is running this reception's demo gifts.");

            try
            {
                await RequireActiveReceptionAsync(db, weddingId, receptionId, ct);

                var removedGifts = 0;
                await using (var tx = await db.Database.BeginTransactionAsync(ct))
                {
                    _ = await db.Weddings.FromSqlInterpolated($"SELECT * FROM inviteme.weddings WHERE id={weddingId} FOR UPDATE")
                        .SingleOrDefaultAsync(ct);

                    var invIds = await db.Set<ReceptionInvitation>().AsNoTracking()
                        .Where(x => x.WeddingId == weddingId)
                        .Select(x => x.Id)
                        .ToArrayAsync(ct);

                    var giftKeyPrefix = $"H:demo-gift-v1:{receptionId:N}:";
                    var legacyKeyPrefix = $"H:demo-rsvp-v1:{receptionId:N}:";
                    removedGifts = await db.Set<Gift>()
                        .Where(g => g.WeddingId == weddingId
                            && (g.Message == DemoMarkers.Gift || g.Message == DemoMarkers.Rsvp)
                            && (g.ReceptionId == receptionId
                                || (g.IdempotencyKey != null && (g.IdempotencyKey.StartsWith(giftKeyPrefix) || g.IdempotencyKey.StartsWith(legacyKeyPrefix)))
                                || (g.GuestId != null && invIds.Contains(g.GuestId.Value))
                                || (g.SourceGuestId != null && invIds.Contains(g.SourceGuestId.Value)))
                            && !db.Set<GiftTransaction>().Any(t => t.GiftId == g.Id))
                        .ExecuteDeleteAsync(ct);

                    if (removedGifts > 0)
                    {
                        db.AuditLogs.Add(AuditLog.ForEntity(
                            weddingId,
                            "wedding_receptions",
                            receptionId,
                            "DEMO_GIFTS_RESET",
                            userId,
                            metadata: JsonSerializer.Serialize(new { removedGifts })));
                        await db.SaveChangesAsync(ct);
                    }

                    await tx.CommitAsync(ct);
                }

                giftProgress.TryRemove((weddingId, receptionId), out _);
                var publisher = scope.ServiceProvider.GetRequiredService<IPlanningChangePublisher>();
                await publisher.PublishAsync(weddingId, new("ReceptionDataChanged", receptionId), ct);
                await publisher.PublishAsync(weddingId, new(GiftRules.ReceivedEvent, receptionId), ct);
                return GetGifts(weddingId, receptionId);
            }
            finally
            {
                await AdvisoryUnlockAsync(connection, lockKey);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<DemoGiftProgress> StartGiftsAsync(
        Guid weddingId,
        Guid receptionId,
        Guid actor,
        StartDemoGifts input,
        InviteMeDbContext db,
        CancellationToken ct)
    {
        if (input is null
            || !double.IsFinite(input.DelaySeconds) || input.DelaySeconds is < 0 or > 60
            || !double.IsFinite(input.GiftRate) || input.GiftRate is <= 0 or > 1
            || input.DefaultGiftAmount is < Gift.MinAmount or > Gift.MaxAmount
            || input.GiftAmounts?.Any(x => !Enum.IsDefined(x.Key) || x.Value is < Gift.MinAmount or > Gift.MaxAmount) == true)
            throw Problem(
                "DEMO_INPUT_INVALID",
                "Interval must be 0–60 seconds; gift rate must be > 0 and <= 1; gift amounts must be 10,000–100,000,000 VND.",
                ProblemKind.BadRequest);

        await gate.WaitAsync(ct);
        try
        {
            if (GetGifts(weddingId, receptionId).Status is "QUEUED" or "RUNNING")
                throw Problem("DEMO_ALREADY_RUNNING", "A demo gifts job is already queued or running.");

            await RequireActiveReceptionAsync(db, weddingId, receptionId, ct);

            var guests = await db.Set<ReceptionInvitation>().Include(x => x.Party).AsNoTracking()
                .Where(x => x.WeddingId == weddingId && x.ArchivedAt == null && x.Party!.ArchivedAt == null)
                .OrderBy(x => x.Id)
                .ToListAsync(ct);
            if (guests.Count == 0)
                throw Problem("DEMO_GUESTS_INVALID", "Import guests into this reception first.");

            var canonicalByPartyId = await ResolveCanonicalPartyGroupsAsync(db, weddingId, ct);
            Guid CanonicalGroup(Guid partyId) => canonicalByPartyId.GetValueOrDefault(partyId, partyId);

            var targetGroups = guests.Select(x => CanonicalGroup(x.PartyId)).ToHashSet();
            var allWeddingInvs = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                .Where(x => x.WeddingId == weddingId)
                .Select(x => new { x.Id, x.PartyId })
                .ToListAsync(ct);
            var groupByGuestId = allWeddingInvs
                .Where(x => targetGroups.Contains(CanonicalGroup(x.PartyId)))
                .ToDictionary(x => x.Id, x => CanonicalGroup(x.PartyId));
            var siblingGuestIds = groupByGuestId.Keys.ToArray();

            var giftRows = siblingGuestIds.Length == 0
                ? []
                : await db.Set<Gift>().AsNoTracking()
                    .Where(g => g.WeddingId == weddingId && g.Status != Gift.Cancelled
                        && ((g.GuestId != null && siblingGuestIds.Contains(g.GuestId.Value))
                            || (g.SourceGuestId != null && siblingGuestIds.Contains(g.SourceGuestId.Value))))
                    .Select(g => new { g.GuestId, g.SourceGuestId, g.Message })
                    .ToListAsync(ct);

            var realGiftPartyIds = new HashSet<Guid>();
            var demoGiftPartyIds = new HashSet<Guid>();
            foreach (var row in giftRows)
            {
                var linkedId = row.GuestId ?? row.SourceGuestId;
                if (linkedId is null || !groupByGuestId.TryGetValue(linkedId.Value, out var pid))
                    continue;
                if (DemoMarkers.IsDemoGift(row.Message))
                    demoGiftPartyIds.Add(pid);
                else
                    realGiftPartyIds.Add(pid);
            }

            var eligible = new List<ReceptionInvitation>(guests.Count);
            var skippedCount = 0;
            foreach (var guest in guests)
            {
                if (realGiftPartyIds.Contains(CanonicalGroup(guest.PartyId)))
                {
                    skippedCount++;
                    continue;
                }
                eligible.Add(guest);
            }

            if (eligible.Count == 0)
            {
                var noOp = new DemoGiftProgress(
                    weddingId,
                    receptionId,
                    "COMPLETED",
                    0,
                    0,
                    0,
                    0,
                    0,
                    Skipped: skippedCount,
                    ElapsedMilliseconds: 0);
                giftProgress[(weddingId, receptionId)] = noOp;
                return noOp;
            }

            var giftTarget = Math.Max(1, (int)Math.Round(eligible.Count * input.GiftRate, MidpointRounding.AwayFromZero));
            var giftSlots = SpreadIndices(eligible.Count, giftTarget, offset: 3);
            var manifest = new List<DemoGiftGuest>(giftSlots.Count);
            var seenRunPartyIds = new HashSet<Guid>(demoGiftPartyIds);

            for (var i = 0; i < eligible.Count; i++)
            {
                if (!giftSlots.Contains(i))
                    continue;
                var guest = eligible[i];
                var amount = input.GiftAmounts?.GetValueOrDefault(guest.Party?.Group ?? GuestGroupKind.OTHER, input.DefaultGiftAmount)
                    ?? input.DefaultGiftAmount;
                var canonicalGroup = CanonicalGroup(guest.PartyId);
                var alreadyGifted = !seenRunPartyIds.Add(canonicalGroup);
                manifest.Add(new(guest.Id, canonicalGroup, amount, AlreadyGifted: alreadyGifted));
            }

            var status = new DemoGiftProgress(
                weddingId,
                receptionId,
                "QUEUED",
                manifest.Count,
                manifest.Count,
                0,
                0,
                0,
                Skipped: skippedCount);
            giftProgress[(weddingId, receptionId)] = status;
            if (!queue.Writer.TryWrite(new DemoGiftRun(weddingId, receptionId, actor, input, manifest.ToArray())))
            {
                giftProgress.TryRemove((weddingId, receptionId), out _);
                throw Problem("DEMO_QUEUE_FULL", "The demo queue is full. Try again later.");
            }
            return status;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task RunGiftsAsync(DemoGiftRun run, CancellationToken ct)
    {
        await using var lockScope = scopes.CreateAsyncScope();
        var connectionString = lockScope.ServiceProvider.GetRequiredService<InviteMeDbContext>().Database.GetConnectionString();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        var lockKey = LockKey("gifts", run.WeddingId, run.ReceptionId);
        if (!await TryAdvisoryLockAsync(connection, lockKey, ct))
            throw Problem("DEMO_ALREADY_RUNNING", "Another server is running this reception's demo gifts.");

        try
        {
            SetGifts(run, p => p with { Status = "RUNNING" });
            var timer = Stopwatch.StartNew();
            Guid? lastGiftId = null;
            var giftLock = new object();
            var giftPublishCount = 0;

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

                        var canonicalMap = await ResolveCanonicalPartyGroupsAsync(db, run.WeddingId, itemCt);
                        var siblingPartyIds = canonicalMap
                            .Where(kvp => kvp.Value == guest.PartyId)
                            .Select(kvp => kvp.Key)
                            .Append(guest.PartyId)
                            .Distinct()
                            .ToArray();
                        var siblingIds = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                            .Where(x => x.WeddingId == run.WeddingId && siblingPartyIds.Contains(x.PartyId))
                            .Select(x => x.Id)
                            .ToArrayAsync(itemCt);
                        var siblingGiftMessages = await db.Set<Gift>().AsNoTracking()
                            .Where(g => g.WeddingId == run.WeddingId && g.Status != Gift.Cancelled
                                && ((g.GuestId != null && siblingIds.Contains(g.GuestId.Value))
                                    || (g.SourceGuestId != null && siblingIds.Contains(g.SourceGuestId.Value))))
                            .Select(g => g.Message)
                            .ToListAsync(itemCt);

                        if (siblingGiftMessages.Any(m => !DemoMarkers.IsDemoGift(m)))
                        {
                            SetGifts(run, p => p with { Processed = p.Processed + 1, Skipped = p.Skipped + 1 });
                            return;
                        }

                        if (!guest.AlreadyGifted && !siblingGiftMessages.Any(DemoMarkers.IsDemoGift))
                        {
                            var method = item.index % 3 == 0 ? Gift.Transfer : Gift.Cash;
                            var giftInput = new RecordGift(method, guest.Amount, guest.Id, Message: DemoMarkers.Gift);
                            await new RecordGiftValidator().ValidateAndThrowAsync(giftInput, itemCt);
                            var gift = await scope.ServiceProvider.GetRequiredService<IGiftStore>()
                                .RecordAsync(run.WeddingId, giftInput, run.Actor, GiftKey(run.ReceptionId, guest.Id), itemCt);
                            lock (giftLock) lastGiftId = gift.Id;
                            if (Interlocked.Increment(ref giftPublishCount) % 10 == 0)
                            {
                                await scope.ServiceProvider.GetRequiredService<IPlanningChangePublisher>()
                                    .PublishAsync(run.WeddingId, new(GiftRules.ReceivedEvent, gift.Id), itemCt);
                            }
                        }

                        SetGifts(run, p => p with
                        {
                            Processed = p.Processed + 1,
                            GiftSucceeded = p.GiftSucceeded + 1
                        });
                    }
                    catch (OperationCanceledException) when (itemCt.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception e)
                    {
                        logger.LogWarning("Demo gift processing failed ({ErrorType}).", e.GetType().Name);
                        var code = e is ApplicationProblemException problem ? problem.Code : "DEMO_GIFT_FAILED";
                        SetGifts(run, p => p with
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
                await publisher.PublishAsync(run.WeddingId, new(GiftRules.ReceivedEvent, lastGiftId ?? run.ReceptionId), ct);
            }

            SetGifts(run, p => p with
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

    private static async Task<Dictionary<Guid, Guid>> ResolveCanonicalPartyGroupsAsync(
        InviteMeDbContext db,
        Guid weddingId,
        CancellationToken ct)
    {
        var map = new Dictionary<Guid, Guid>();
        var links = await db.Set<LegacyPartyInvitationLink>().AsNoTracking()
            .Where(x => x.WeddingId == weddingId)
            .Select(x => new { x.LocalPartyId, x.OriginalPartyId })
            .ToListAsync(ct);
        foreach (var link in links)
            map[link.LocalPartyId] = link.OriginalPartyId;

        var reconciliations = await db.Set<PartyMigrationReconciliation>().AsNoTracking()
            .Where(x => x.WeddingId == weddingId && x.LocalPartyId != null && x.Kind != "UNALLOCATED_MEMBER_ISOLATED")
            .Select(x => new { LocalPartyId = x.LocalPartyId!.Value, x.OriginalPartyId })
            .ToListAsync(ct);
        foreach (var rec in reconciliations)
            map.TryAdd(rec.LocalPartyId, rec.OriginalPartyId);

        return map;
    }
}
