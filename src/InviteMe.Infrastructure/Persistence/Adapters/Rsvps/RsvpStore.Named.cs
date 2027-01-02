using System.Text.Json;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Domain.Audit;
using InviteMe.Domain.CheckIn;
using InviteMe.Domain.Common;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.Seating;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;
using static InviteMe.Infrastructure.Persistence.Adapters.PlanningPersistence;

namespace InviteMe.Infrastructure.Persistence.Adapters.Rsvps;

public sealed partial class RsvpStore
{
    private async Task<RsvpWriteResult> SaveNamedRsvp(Wedding wedding, ReceptionInvitation invitation, RsvpResponse? response,
        List<Guest> members, Guid? actor, SubmitRsvp input, string status, bool allowIdentityEdits,
        RsvpChangeRequest? approved, DateTimeOffset now, CancellationToken ct, bool forceChanged = false)
    {
        var original = members.ToDictionary(p => p.Id, p => p.AttendanceStatus);
        var originalNames = members.ToDictionary(p => p.Id, p => p.FullName);
        var originalStatus = response?.Status;
        var originalSize = response?.ConfirmedPartySize;
        var first = members.FirstOrDefault();
        var originalDietary = first?.DietaryNote;
        var originalDietaries = members.ToDictionary(p => p.Id, p => p.DietaryNote);
        var hasAttendeeDietary = false;
        var targets = members.ToDictionary(p => p.Id, _ => Pending);
        var (confirm, maybe) = Headcount(input);
        var orders = members.Select(p => p.InvitationOrder).DefaultIfEmpty().Max();
        if (input.Note != DemoMarkers.Rsvp)
            await db.Set<GuestCheckIn>().Where(c => c.Guest.ReceptionInvitationId == invitation.Id && c.ExceptionReason == DemoMarkers.CheckIn).ExecuteDeleteAsync(ct);
        var checkedIn = await db.Set<GuestCheckIn>().Where(c => c.Guest.ReceptionInvitationId == invitation.Id && c.ExceptionReason != DemoMarkers.CheckIn)
            .Select(c => c.GuestId).ToHashSetAsync(ct);
        if (input.Attendees is { } attendees)
        {
            var claimed = new HashSet<Guid>();
            var answers = new List<RsvpAttendee>(attendees.Count);
            foreach (var entry in attendees)
            {
                var id = entry.GuestId ?? entry.NamedGuestId;
                var member = id.HasValue ? members.Find(p => p.Id == id) : null;
                if (entry.Decision == Declined && member is null)
                {
                    answers.Add(entry with { NamedGuestId = null, FullName = Normalize(entry.FullName) });
                    continue;
                }
                if (member is null)
                {
                    if (!PlanningText.Valid(entry.FullName, 150, required: true))
                        throw Rule("RSVP_COMPANION_NAME_REQUIRED", "Vui lòng nhập tên người đi cùng.");
                    member = new Guest { Id = entry.GuestId ?? Guid.NewGuid(), WeddingId = wedding.Id, ReceptionInvitationId = invitation.Id,
                        Origin = approved is not null ? GuestOrigin.HostApprovedExtra : actor is null ? GuestOrigin.GuestPlusOne : GuestOrigin.HostInvited,
                        Side = invitation.Side, Group = invitation.Group ?? GuestGroupKind.OTHER, FullName = PlanningText.Clean(entry.FullName) };
                    db.Add(member);
                }
                if (!claimed.Add(member.Id)) throw Rule("RSVP_INVALID_PARTICIPANT", "Mỗi người chỉ được phản hồi một lần.");
                if (member.InvitationOrder == 0) member.InvitationOrder = ++orders;
                if (!members.Contains(member)) members.Add(member);
                var canRename = allowIdentityEdits || (actor is null && approved is null && member.Origin == GuestOrigin.GuestPlusOne);
                if (canRename && entry.FullName is not null)
                {
                    if (!PlanningText.Valid(entry.FullName, 150, required: true))
                        throw Rule("RSVP_COMPANION_NAME_REQUIRED", "Vui lòng nhập tên người đi cùng hợp lệ.");
                    var corrected = PlanningText.Clean(entry.FullName);
                    if (member.FullName != corrected)
                    {
                        member.FullName = corrected;
                        member.Version++;
                    }
                }
                targets[member.Id] = entry.Decision;
                if (entry.DietaryNote is not null)
                {
                    hasAttendeeDietary = true;
                    member.DietaryNote = entry.Decision == Declined ? null : Normalize(entry.DietaryNote);
                }
                answers.Add(entry with { NamedGuestId = member.Id, GuestId = member.Id, FullName = member.FullName });
            }
            input = input with { Attendees = answers };
        }
        else
        {
            var ordered = members.OrderBy(p => !checkedIn.Contains(p.Id)).ThenBy(p => p.InvitationOrder).ToArray();
            var accepted = status == RsvpResponse.Maybe ? maybe : confirm;
            foreach (var (member, index) in ordered.Select((member, index) => (member, index)))
                targets[member.Id] = index < accepted ? status : status == Declined || member.AttendanceStatus != Pending ? Declined : Pending;
            if (input.People is { } names)
            {
                var specified = names.Where(p => p.NamedGuestId.HasValue).Select(p => p.NamedGuestId!.Value).ToHashSet();
                var available = new Queue<Guest>(ordered.Where(p => !specified.Contains(p.Id) && targets[p.Id] == status));
                foreach (var name in names)
                {
                    var person = name.NamedGuestId is { } id ? members.Find(p => p.Id == id) : available.Count == 0 ? null : available.Dequeue();
                    if (person is null || targets[person.Id] != status) throw Rule("RSVP_INVALID_PARTICIPANT", "Danh sách tên không khớp với số người tham dự.");
                    if (allowIdentityEdits && Normalize(name.FullName) is { } text && person.FullName != text)
                    { person.FullName = text; person.Version++; }
                }
            }
        }
        if (checkedIn.Any(id => targets.GetValueOrDefault(id) != Attending))
            throw Rule("RSVP_ALREADY_CHECKED_IN", "Khách đã check-in. Hãy hủy check-in trước khi đổi trạng thái tham dự.");

        // Marked "Không đến" at the desk, but now says yes: expected again.
        foreach (var member in members.Where(p => p.SeatReleasedAt is not null && targets[p.Id] == Attending && original.GetValueOrDefault(p.Id) != Attending))
            member.SeatReleasedAt = null;

        // While receiving, someone who now says yes takes one of the places left over, like any other late arrival.
        if (actor is not null && await db.ReceptionHasStartedAsync(wedding.Id, ct, db.Entry(invitation).Property<Guid?>("ReceptionId").CurrentValue))
        {
            int Kept(Func<Guest, string?> status) => members.Count(p => status(p) == Attending && p.SeatReleasedAt is null && !checkedIn.Contains(p.Id));
            var added = Kept(p => targets[p.Id]) - Kept(p => original.GetValueOrDefault(p.Id));
            var hall = await ReceptionGuestPersistence.HallUsageAsync(db, wedding.Id, ct);
            if (added > 0 && hall.Kept + added > hall.Max)
                throw Rule("RSVP_NO_ROOM", $"Tiệc đang đón khách và chỉ còn dư {Math.Max(0, hall.Max!.Value - hall.Kept)} chỗ, không đủ cho {added} người. Khách vẫn đến thì ghi nhận tại quầy.");
        }

        first ??= members.FirstOrDefault();
        if (!hasAttendeeDietary && first is not null && input.DietaryNote is not null) first.DietaryNote = Normalize(input.DietaryNote);
        var note = input.Note is null ? response?.Note : Normalize(input.Note);
        var payload = input.Attendees is null ? null : JsonSerializer.Serialize(input with { ExpectedVersion = 0, Source = null }, SnapshotJson);
        var additions = members.Count - original.Count;
        var changed = forceChanged || originalStatus != status || originalSize != confirm || response?.MaybePartySize != maybe ||
            members.Any(p => original.GetValueOrDefault(p.Id) != targets[p.Id]);
        var otherChanges = !SameResponse(response?.ResponsePayload, payload) || note != response?.Note ||
            first?.DietaryNote != originalDietary ||
            members.Any(p => originalDietaries.GetValueOrDefault(p.Id) != p.DietaryNote) ||
            members.Any(p => originalNames.GetValueOrDefault(p.Id) != p.FullName);
        var hostAccepts = actor is not null && status == Attending;
        if (changed || otherChanges || hostAccepts && response?.AcceptedPartySize != confirm)
        {
            foreach (var member in members) member.AttendanceStatus = targets[member.Id];
            if (additions > 0)
            {
                invitation.Version++;
                db.AuditLogs.Add(AuditLog.ForEntity(wedding.Id, "reception_invitations", invitation.Id, "RSVP_EXTRA_GUESTS_ADDED", actor,
                    metadata: JsonSerializer.Serialize(new { addedGuests = additions, autoApproved = actor is null && approved is null }, SnapshotJson)));
            }
            var reason = approved is not null ? "RSVP_CHANGE_APPROVED" : response is null ? "RSVP_SUBMITTED" : "RSVP_UPDATED";
            if (response is null) { response = RsvpResponse.Create(wedding.Id, invitation.Id, now); db.Add(response); }
            response.Submit(status, confirm, maybe, now);
            response.SetNote(note, now); response.SetResponse(payload); response.Advance();
            if (hostAccepts) response.Accept(now);
            if (changed) db.Add(RsvpResponseHistory.Record(response.Id, originalStatus, originalSize, status, confirm,
                originalStatus is null ? null : NamedSnapshot(originalStatus, originalSize!.Value, original), NamedSnapshot(status, confirm, targets),
                actor, invitation.Id, reason, now));
            db.AuditLogs.Add(Audit(wedding.Id, response.Id, reason, actor, invitation.Id, input, approved));
        }
        else if (await db.Set<RsvpChangeRequest>().AnyAsync(x => x.ReceptionInvitationId == invitation.Id && x.Status == RsvpChangeRequest.Rejected &&
            x.ResolvedAt > response!.UpdatedAt, ct))
            response!.Reaffirm(now);
        var originalIds = original.Keys.ToArray();
        var seatedIds = await db.Set<SeatAssignment>().Where(a => originalIds.Contains(a.GuestId))
            .Select(a => a.GuestId).ToListAsync(ct);
        var attention = seatedIds.Where(id => original[id] != targets[id] && targets[id] != Attending).ToArray();
        foreach (var id in attention)
            db.AuditLogs.Add(AuditLog.ForEntity(wedding.Id, "seat_assignments", id, "SEAT_NEEDS_ATTENTION", actor));
        await Settle(invitation.Id, approved, actor, now, ct);
        await db.SaveChangesAsync(ct);
        return new(wedding.Id, await State(invitation, ct), attention.Length > 0 || additions > 0 && seatedIds.Count > 0);
    }

    private static string NamedSnapshot(string status, int confirmedPartySize, Dictionary<Guid, string> attendance) =>
        JsonSerializer.Serialize(new { status, confirmedPartySize, guests = attendance.OrderBy(p => p.Key)
            .Select(p => new { guestId = p.Key, attendanceStatus = p.Value }) }, SnapshotJson);
}
