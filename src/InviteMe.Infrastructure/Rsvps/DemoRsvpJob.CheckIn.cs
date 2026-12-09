using System.Diagnostics;
using System.Text.Json;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Billing;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Domain.Audit;
using InviteMe.Domain.CheckIn;
using InviteMe.Domain.Common;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Rsvps;
using InviteMe.Infrastructure.Persistence;
using InviteMe.Infrastructure.Persistence.Adapters;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace InviteMe.Infrastructure.Rsvps;

internal sealed record DemoCheckInSlot(Guid PlaceId, Guid? ParticipantId);

internal sealed record DemoCheckInGuest(
    Guid Id,
    Guid? PreflightRsvpId,
    int? PreflightRsvpVersion,
    int MaxSlotBudget);

internal sealed record DemoCheckInRun(
    Guid WeddingId,
    Guid ReceptionId,
    Guid Actor,
    StartDemoCheckIn Input,
    DemoCheckInGuest[] Guests,
    int? MaxCapacity) : DemoWorkItem(WeddingId, ReceptionId, Actor);

public sealed partial class DemoRsvpJob
{
    async Task<DemoCheckInProgress> IDemoCheckInRunner.StartAsOwnerAsync(
        Guid weddingId,
        Guid receptionId,
        Guid? userId,
        StartDemoCheckIn input,
        CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ReceptionExecutionContext>().Bind(weddingId, receptionId);
        var db = scope.ServiceProvider.GetRequiredService<InviteMeDbContext>();
        await RequireOwnerAsync(db, userId, weddingId, ct);
        var plans = scope.ServiceProvider.GetRequiredService<IWeddingEntitlements>();
        return await StartCheckInAsync(weddingId, receptionId, userId!.Value, input, db, plans, ct);
    }

    async Task<DemoCheckInProgress> IDemoCheckInRunner.GetAsOwnerAsync(
        Guid weddingId,
        Guid receptionId,
        Guid? userId,
        CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<InviteMeDbContext>();
        await RequireOwnerAsync(db, userId, weddingId, ct);
        await RequireActiveReceptionAsync(db, weddingId, receptionId, ct);
        return GetCheckIn(weddingId, receptionId);
    }

    async Task<DemoCheckInProgress> IDemoCheckInRunner.ResetAsOwnerAsync(
        Guid weddingId,
        Guid receptionId,
        Guid? userId,
        CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ReceptionExecutionContext>().Bind(weddingId, receptionId);
        var db = scope.ServiceProvider.GetRequiredService<InviteMeDbContext>();
        await RequireOwnerAsync(db, userId, weddingId, ct);
        await scope.ServiceProvider.GetRequiredService<IWeddingEntitlements>()
            .RequireFeatureAsync(weddingId, PlanFeature.Checkin, ct);

        await gate.WaitAsync(ct);
        try
        {
            if (GetCheckIn(weddingId, receptionId).Status is "QUEUED" or "RUNNING")
                throw Problem("DEMO_ALREADY_RUNNING", "Cannot reset demo check-ins while a demo check-in job is queued or running.");

            await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
            await connection.OpenAsync(ct);
            var lockKey = LockKey("checkin", weddingId, receptionId);
            if (!await TryAdvisoryLockAsync(connection, lockKey, ct))
                throw Problem("DEMO_ALREADY_RUNNING", "Another server is running this reception's demo check-in.");

            try
            {
                await RequireActiveReceptionAsync(db, weddingId, receptionId, ct);

                var removedCheckIns = 0;
                await using (var tx = await db.Database.BeginTransactionAsync(ct))
                {
                    _ = await db.Weddings.FromSqlInterpolated($"SELECT * FROM inviteme.weddings WHERE id={weddingId} FOR UPDATE")
                        .SingleOrDefaultAsync(ct);

                    removedCheckIns = await db.Set<GuestCheckIn>()
                        .Where(c => c.WeddingId == weddingId
                            && EF.Property<Guid?>(c, "ReceptionId") == receptionId
                            && c.ExceptionReason == DemoMarkers.CheckIn)
                        .ExecuteDeleteAsync(ct);

                    if (removedCheckIns > 0)
                    {
                        db.AuditLogs.Add(AuditLog.ForEntity(
                            weddingId,
                            "wedding_receptions",
                            receptionId,
                            "DEMO_CHECKIN_RESET",
                            userId,
                            metadata: JsonSerializer.Serialize(new { removedCheckIns })));
                        await db.SaveChangesAsync(ct);
                    }

                    await tx.CommitAsync(ct);
                }

                checkInProgress.TryRemove((weddingId, receptionId), out _);
                var publisher = scope.ServiceProvider.GetRequiredService<IPlanningChangePublisher>();
                await publisher.PublishAsync(weddingId, new("ReceptionDataChanged", receptionId), ct);
                await publisher.PublishAsync(weddingId, new("GuestCheckInVoided", receptionId), ct);
                return GetCheckIn(weddingId, receptionId);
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

    public async Task<DemoCheckInProgress> StartCheckInAsync(
        Guid weddingId,
        Guid receptionId,
        Guid actor,
        StartDemoCheckIn input,
        InviteMeDbContext db,
        IWeddingEntitlements plans,
        CancellationToken ct)
    {
        if (input is null
            || !double.IsFinite(input.DelaySeconds) || input.DelaySeconds is < 0 or > 60
            || !double.IsFinite(input.ArrivalRate) || input.ArrivalRate is <= 0 or > 1)
            throw Problem("DEMO_INPUT_INVALID", "Interval must be 0–60 seconds; arrival rate must be > 0 and <= 1.", ProblemKind.BadRequest);

        await gate.WaitAsync(ct);
        try
        {
            if (GetCheckIn(weddingId, receptionId).Status is "QUEUED" or "RUNNING")
                throw Problem("DEMO_ALREADY_RUNNING", "A demo check-in job is already queued or running.");

            await RequireActiveReceptionAsync(db, weddingId, receptionId, ct);
            await plans.RequireFeatureAsync(weddingId, PlanFeature.Checkin, ct);

            var guests = await db.Set<ReceptionInvitation>()
                .Include(x => x.Party)
                .Include(x => x.Slots)
                .AsNoTracking()
                .Where(x => x.WeddingId == weddingId && x.ArchivedAt == null && x.Party!.ArchivedAt == null)
                .OrderBy(x => x.Id)
                .ToListAsync(ct);
            if (guests.Count == 0 || guests.All(x => x.Slots.All(s => s.ArchivedAt != null)))
                throw Problem("DEMO_GUESTS_INVALID", "Import guests with allocated places into this reception first.");

            var ids = guests.Select(x => x.Id).ToArray();
            var responses = await db.Set<RsvpResponse>().AsNoTracking()
                .Where(x => x.WeddingId == weddingId && ids.Contains(x.GuestId))
                .ToDictionaryAsync(x => x.GuestId, ct);
            var existingCheckIns = await db.Set<GuestCheckIn>().AsNoTracking()
                .Where(x => x.WeddingId == weddingId && ids.Contains(x.GuestId))
                .Select(x => new { x.GuestId, x.PlaceId, IsDemo = x.ExceptionReason == DemoMarkers.CheckIn })
                .ToListAsync(ct);

            var realCheckedInGuestIds = existingCheckIns.Where(x => !x.IsDemo).Select(x => x.GuestId).ToHashSet();
            var demoCheckedInPlaceIds = existingCheckIns.Where(x => x.IsDemo).Select(x => x.PlaceId).ToHashSet();

            var policy = (await ReceptionPolicyPersistence.Read(db, weddingId, ct)).RsvpCheckInPolicy;
            var required = policy == WeddingRsvpSettings.CheckInRequired;

            var eligible = new List<(ReceptionInvitation Guest, RsvpResponse? Rsvp, InvitationSlot[] Slots)>();
            var skippedCount = 0;
            var hasAnyAttendingSlotInReception = false;
            var hasAnyRealCheckedInNonDeclined = false;

            foreach (var guest in guests)
            {
                responses.TryGetValue(guest.Id, out var rsvp);
                var activeSlots = guest.Slots.Where(s => s.ArchivedAt == null).OrderBy(s => s.Position).ToArray();
                var attendingSlots = rsvp?.Status == RsvpResponse.Attending
                    ? activeSlots.Where(s => s.ParticipantId != null && s.AttendanceStatus == RsvpResponse.Attending).ToArray()
                    : [];
                if (attendingSlots.Length > 0)
                    hasAnyAttendingSlotInReception = true;

                if (realCheckedInGuestIds.Contains(guest.Id))
                {
                    skippedCount++;
                    if (rsvp?.Status != RsvpResponse.Declined)
                        hasAnyRealCheckedInNonDeclined = true;
                    continue;
                }

                if (activeSlots.Length == 0)
                {
                    skippedCount++;
                    continue;
                }

                if (required)
                {
                    if (attendingSlots.Length > 0)
                        eligible.Add((guest, rsvp, attendingSlots));
                }
                else
                {
                    if (rsvp?.Status == RsvpResponse.Declined)
                        continue;

                    var selectedSlots = rsvp?.Status == RsvpResponse.Attending
                        ? attendingSlots
                        : rsvp?.Status == RsvpResponse.Maybe
                            ? activeSlots.Where(s => s.ParticipantId != null && s.AttendanceStatus != RsvpResponse.Declined).ToArray()
                            : activeSlots.Where(s => s.AttendanceStatus != RsvpResponse.Declined).ToArray();
                    if (selectedSlots.Length > 0)
                        eligible.Add((guest, rsvp, selectedSlots));
                }
            }

            if (eligible.Count == 0)
            {
                if (required)
                {
                    if (!hasAnyAttendingSlotInReception)
                        throw Problem(
                            "DEMO_CHECKIN_REQUIRES_RSVP",
                            "This reception requires RSVP confirmation before check-in. Run Demo RSVP first or switch check-in policy to optional.");

                    var noOp = new DemoCheckInProgress(
                        weddingId,
                        receptionId,
                        "COMPLETED",
                        0,
                        0,
                        0,
                        0,
                        Skipped: skippedCount,
                        ElapsedMilliseconds: 0);
                    checkInProgress[(weddingId, receptionId)] = noOp;
                    return noOp;
                }

                if (skippedCount > 0 && hasAnyRealCheckedInNonDeclined)
                {
                    var noOp = new DemoCheckInProgress(
                        weddingId,
                        receptionId,
                        "COMPLETED",
                        0,
                        0,
                        0,
                        0,
                        Skipped: skippedCount,
                        ElapsedMilliseconds: 0);
                    checkInProgress[(weddingId, receptionId)] = noOp;
                    return noOp;
                }

                throw Problem("DEMO_CHECKIN_NO_ELIGIBLE_GUESTS", "No eligible non-declined guests are available for demo check-in.");
            }

            var targetCount = Math.Max(1, (int)Math.Round(eligible.Count * input.ArrivalRate, MidpointRounding.AwayFromZero));
            var chosenIndices = SpreadIndices(eligible.Count, targetCount, offset: 1);
            var chosen = new List<(ReceptionInvitation Guest, RsvpResponse? Rsvp, InvitationSlot[] Slots)>(chosenIndices.Count);
            for (var i = 0; i < eligible.Count; i++)
            {
                if (chosenIndices.Contains(i))
                    chosen.Add(eligible[i]);
            }

            var maxCapacity = await ReceptionGuestPersistence.CapacityAsync(db, weddingId, ct);
            var manifest = new List<DemoCheckInGuest>(chosen.Count);

            if (maxCapacity is { } max)
            {
                var currentlyArrived = await ReceptionGuestPersistence.ArrivedCountAsync(db, weddingId, ct);
                var newConfirmedPlaces = chosen
                    .Where(x => x.Rsvp?.Status == RsvpResponse.Attending)
                    .Sum(x => x.Slots.Count(s => !demoCheckedInPlaceIds.Contains(s.Id)));
                var remainingUnconfirmedBudget = Math.Max(0, max - currentlyArrived - newConfirmedPlaces);

                foreach (var entry in chosen)
                {
                    if (entry.Rsvp?.Status == RsvpResponse.Attending)
                    {
                        manifest.Add(new(
                            entry.Guest.Id,
                            entry.Rsvp.Id,
                            entry.Rsvp.Version,
                            entry.Slots.Length));
                    }
                    else
                    {
                        var keptCount = 0;
                        foreach (var slot in entry.Slots)
                        {
                            if (demoCheckedInPlaceIds.Contains(slot.Id))
                            {
                                keptCount++;
                            }
                            else if (remainingUnconfirmedBudget > 0)
                            {
                                keptCount++;
                                remainingUnconfirmedBudget--;
                            }
                        }

                        if (keptCount > 0)
                            manifest.Add(new(entry.Guest.Id, entry.Rsvp?.Id, entry.Rsvp?.Version, keptCount));
                    }
                }

                if (manifest.Count == 0)
                    throw Problem("CAPACITY_EXCEEDED", $"Venue capacity ({max}) is already full; no unconfirmed guests can be checked in.");
            }
            else
            {
                foreach (var entry in chosen)
                {
                    manifest.Add(new(
                        entry.Guest.Id,
                        entry.Rsvp?.Id,
                        entry.Rsvp?.Version,
                        entry.Slots.Length));
                }
            }

            var status = new DemoCheckInProgress(
                weddingId,
                receptionId,
                "QUEUED",
                manifest.Count,
                0,
                0,
                0,
                Skipped: skippedCount);
            checkInProgress[(weddingId, receptionId)] = status;
            if (!queue.Writer.TryWrite(new DemoCheckInRun(weddingId, receptionId, actor, input, manifest.ToArray(), maxCapacity)))
            {
                checkInProgress.TryRemove((weddingId, receptionId), out _);
                throw Problem("DEMO_QUEUE_FULL", "The demo queue is full. Try again later.");
            }
            return status;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task RunCheckInAsync(DemoCheckInRun run, CancellationToken ct)
    {
        await using var lockScope = scopes.CreateAsyncScope();
        var connectionString = lockScope.ServiceProvider.GetRequiredService<InviteMeDbContext>().Database.GetConnectionString();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        var lockKey = LockKey("checkin", run.WeddingId, run.ReceptionId);
        if (!await TryAdvisoryLockAsync(connection, lockKey, ct))
            throw Problem("DEMO_ALREADY_RUNNING", "Another server is running this reception's demo check-in.");

        try
        {
            SetCheckIn(run, p => p with { Status = "RUNNING" });
            var timer = Stopwatch.StartNew();
            var checkInPublishCount = 0;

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
                        var clock = scope.ServiceProvider.GetRequiredService<TimeProvider>();

                        await EnsureActiveTargetAsync(db, run.WeddingId, run.ReceptionId, run.Actor, guest.Id, itemCt);

                        if (await db.Set<GuestCheckIn>().AsNoTracking()
                            .AnyAsync(x => x.WeddingId == run.WeddingId && x.GuestId == guest.Id
                                && (x.ExceptionReason == null || x.ExceptionReason != DemoMarkers.CheckIn), itemCt))
                        {
                            SetCheckIn(run, p => p with { Processed = p.Processed + 1, Skipped = p.Skipped + 1 });
                            return;
                        }

                        var currentRsvp = await db.Set<RsvpResponse>().AsNoTracking()
                            .SingleOrDefaultAsync(x => x.WeddingId == run.WeddingId && x.GuestId == guest.Id, itemCt);

                        // If a real non-demo RSVP was submitted or updated after preflight, skip cleanly without inserting demo check-ins.
                        if (currentRsvp is not null
                            && currentRsvp.Note != DemoMarkers.Rsvp
                            && (currentRsvp.Id != guest.PreflightRsvpId || currentRsvp.Version != guest.PreflightRsvpVersion))
                        {
                            SetCheckIn(run, p => p with { Processed = p.Processed + 1, Skipped = p.Skipped + 1 });
                            return;
                        }

                        var livePolicy = (await ReceptionPolicyPersistence.Read(db, run.WeddingId, itemCt)).RsvpCheckInPolicy;
                        var liveRsvpStatus = currentRsvp?.Status;

                        if (livePolicy == WeddingRsvpSettings.CheckInRequired && liveRsvpStatus != RsvpResponse.Attending)
                        {
                            SetCheckIn(run, p => p with { Processed = p.Processed + 1, Skipped = p.Skipped + 1 });
                            return;
                        }

                        if (liveRsvpStatus == RsvpResponse.Declined)
                        {
                            SetCheckIn(run, p => p with { Processed = p.Processed + 1, Skipped = p.Skipped + 1 });
                            return;
                        }

                        var liveActiveSlots = await (from place in db.Set<InvitationSlot>().AsNoTracking()
                                                     where place.InvitationId == guest.Id && place.ArchivedAt == null
                                                     join participant in db.Set<InvitationSlot>().AsNoTracking()
                                                         on place.ParticipantId equals (Guid?)participant.Id into participants
                                                     from participant in participants.DefaultIfEmpty()
                                                     orderby place.Position
                                                     select new
                                                     {
                                                         place.Id,
                                                         place.ParticipantId,
                                                         PlaceAttendance = place.AttendanceStatus,
                                                         ParticipantAttendance = participant == null ? null : participant.AttendanceStatus,
                                                         ParticipantArchived = participant != null && participant.ArchivedAt != null
                                                     }).ToListAsync(itemCt);

                        DemoCheckInSlot[] targetSlots;
                        if (liveRsvpStatus == RsvpResponse.Attending)
                        {
                            targetSlots = liveActiveSlots
                                .Where(s => s.ParticipantId != null
                                    && !s.ParticipantArchived
                                    && s.ParticipantAttendance == RsvpResponse.Attending)
                                .Select(s => new DemoCheckInSlot(s.Id, s.ParticipantId))
                                .ToArray();
                        }
                        else if (liveRsvpStatus == RsvpResponse.Maybe)
                        {
                            targetSlots = liveActiveSlots
                                .Where(s => s.ParticipantId != null
                                    && !s.ParticipantArchived
                                    && s.ParticipantAttendance != RsvpResponse.Declined)
                                .Take(guest.MaxSlotBudget)
                                .Select(s => new DemoCheckInSlot(s.Id, s.ParticipantId))
                                .ToArray();
                        }
                        else
                        {
                            targetSlots = liveActiveSlots
                                .Where(s => !s.ParticipantArchived
                                    && s.ParticipantAttendance != RsvpResponse.Declined
                                    && s.PlaceAttendance != RsvpResponse.Declined)
                                .Take(guest.MaxSlotBudget)
                                .Select(s => new DemoCheckInSlot(s.Id, s.ParticipantId))
                                .ToArray();
                        }

                        if (targetSlots.Length == 0)
                        {
                            SetCheckIn(run, p => p with { Processed = p.Processed + 1, Skipped = p.Skipped + 1 });
                            return;
                        }

                        var targetPlaceIds = targetSlots.Select(s => s.PlaceId).ToArray();
                        await db.Set<GuestCheckIn>()
                            .Where(c => c.WeddingId == run.WeddingId
                                && c.GuestId == guest.Id
                                && c.ExceptionReason == DemoMarkers.CheckIn
                                && !targetPlaceIds.Contains(c.PlaceId))
                            .ExecuteDeleteAsync(itemCt);

                        var method = liveRsvpStatus == RsvpResponse.Attending ? CheckInMethod.Normal : CheckInMethod.CounterVerified;
                        var originalRsvpStatus = liveRsvpStatus ?? "NOT_RESPONDED";
                        var now = clock.GetUtcNow();
                        var placeCount = 0;

                        if (run.MaxCapacity is { } maxCap && liveRsvpStatus != RsvpResponse.Attending)
                        {
                            await using var tx = await db.Database.BeginTransactionAsync(itemCt);
                            _ = await db.Weddings.FromSqlInterpolated($"SELECT * FROM inviteme.weddings WHERE id={run.WeddingId} FOR UPDATE")
                                .SingleOrDefaultAsync(itemCt);

                            var existingOnSlots = await db.Set<GuestCheckIn>().AsNoTracking()
                                .Where(x => targetPlaceIds.Contains(x.PlaceId))
                                .Select(x => new { x.PlaceId, IsDemo = x.ExceptionReason == DemoMarkers.CheckIn })
                                .ToDictionaryAsync(x => x.PlaceId, x => x.IsDemo, itemCt);

                            var arrived = await ReceptionGuestPersistence.ArrivedCountAsync(db, run.WeddingId, itemCt);
                            foreach (var slot in targetSlots)
                            {
                                if (existingOnSlots.TryGetValue(slot.PlaceId, out var isDemo))
                                {
                                    if (isDemo)
                                    {
                                        await SyncDemoCheckInSlotAsync(db, slot, method, originalRsvpStatus, itemCt);
                                        placeCount++;
                                    }
                                    continue;
                                }
                                if (arrived >= maxCap)
                                    break;

                                var rows = await InsertDemoCheckInSqlAsync(
                                    db,
                                    run.WeddingId,
                                    run.ReceptionId,
                                    guest.Id,
                                    slot,
                                    now,
                                    run.Actor,
                                    method,
                                    originalRsvpStatus,
                                    itemCt);
                                if (rows > 0)
                                {
                                    placeCount++;
                                    arrived++;
                                }
                            }
                            await tx.CommitAsync(itemCt);
                        }
                        else
                        {
                            foreach (var slot in targetSlots)
                            {
                                var rows = await InsertDemoCheckInSqlAsync(
                                    db,
                                    run.WeddingId,
                                    run.ReceptionId,
                                    guest.Id,
                                    slot,
                                    now,
                                    run.Actor,
                                    method,
                                    originalRsvpStatus,
                                    itemCt);
                                if (rows > 0)
                                {
                                    placeCount++;
                                }
                                else if (await db.Set<GuestCheckIn>().AsNoTracking()
                                    .AnyAsync(x => x.PlaceId == slot.PlaceId && x.ExceptionReason == DemoMarkers.CheckIn, itemCt))
                                {
                                    await SyncDemoCheckInSlotAsync(db, slot, method, originalRsvpStatus, itemCt);
                                    placeCount++;
                                }
                            }
                        }

                        SetCheckIn(run, p => p with
                        {
                            Processed = p.Processed + 1,
                            CheckedInPlaces = p.CheckedInPlaces + placeCount
                        });

                        if (placeCount > 0 && Interlocked.Increment(ref checkInPublishCount) % 10 == 0)
                        {
                            await scope.ServiceProvider.GetRequiredService<IPlanningChangePublisher>()
                                .PublishAsync(run.WeddingId, new("GuestCheckedIn", guest.Id), itemCt);
                        }
                    }
                    catch (OperationCanceledException) when (itemCt.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception e)
                    {
                        logger.LogWarning("Demo check-in processing failed ({ErrorType}).", e.GetType().Name);
                        var code = e is ApplicationProblemException problem ? problem.Code : "DEMO_CHECKIN_FAILED";
                        SetCheckIn(run, p => p with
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
                await publisher.PublishAsync(run.WeddingId, new("GuestCheckedIn", run.ReceptionId), ct);
            }

            SetCheckIn(run, p => p with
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

    private static Task<int> InsertDemoCheckInSqlAsync(
        InviteMeDbContext db,
        Guid weddingId,
        Guid receptionId,
        Guid guestId,
        DemoCheckInSlot slot,
        DateTimeOffset now,
        Guid actor,
        string method,
        string originalRsvpStatus,
        CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO inviteme.guest_check_ins
                ("Id", "WeddingId", "GuestId", "PlaceId", "ParticipantId", "CheckedInAt", "CheckedInBy", "ExceptionReason", "Kind", "CheckInMethod", "OriginalRsvpStatus", reception_id)
            VALUES
                ({Guid.NewGuid()}, {weddingId}, {guestId}, {slot.PlaceId}, {slot.ParticipantId}, {now}, {actor}, {DemoMarkers.CheckIn},
                 {CheckInKind.Invited}, {method}, {originalRsvpStatus}, {receptionId})
            ON CONFLICT ("PlaceId") DO NOTHING
            """, ct);

    private static Task SyncDemoCheckInSlotAsync(
        InviteMeDbContext db,
        DemoCheckInSlot slot,
        string method,
        string originalRsvpStatus,
        CancellationToken ct) =>
        db.Set<GuestCheckIn>()
            .Where(c => c.PlaceId == slot.PlaceId && c.ExceptionReason == DemoMarkers.CheckIn)
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.ParticipantId, slot.ParticipantId)
                .SetProperty(c => c.CheckInMethod, method)
                .SetProperty(c => c.OriginalRsvpStatus, originalRsvpStatus), ct);
}
