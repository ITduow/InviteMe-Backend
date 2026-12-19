using System.Text.Json;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Domain.Guests;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.Infrastructure.Persistence.Adapters;

internal static class LegacyPartyTokenPersistence
{
    public static Task<List<LegacyPartyInvitationLink>> FindLinksAsync(
        InviteMeDbContext db,
        string token,
        CancellationToken ct,
        bool asNoTracking = true)
    {
        var query = db.Set<LegacyPartyInvitationLink>().Where(x => x.Token == token);
        if (asNoTracking) query = query.AsNoTracking();
        return query.OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).ToListAsync(ct);
    }

    public static Dictionary<Guid, Guid> ParseForwardMap(string? json)
    {
        var result = new Dictionary<Guid, Guid>();
        if (string.IsNullOrWhiteSpace(json)) return result;
        try
        {
            var raw = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            if (raw is null) return result;
            foreach (var (k, v) in raw)
            {
                if (Guid.TryParse(k, out var canonical) && Guid.TryParse(v, out var local))
                    result[canonical] = local;
            }
        }
        catch (JsonException)
        {
            // Ignore malformed JSON and fall back to identity mapping.
        }
        return result;
    }

    public static Dictionary<Guid, Guid> BuildReverseMap(IReadOnlyDictionary<Guid, Guid> forwardMap)
    {
        var reverse = new Dictionary<Guid, Guid>();
        foreach (var (canonical, local) in forwardMap)
            reverse[local] = canonical;
        return reverse;
    }

    public static string SerializeForwardMap(IReadOnlyDictionary<Guid, Guid> forwardMap) =>
        JsonSerializer.Serialize(forwardMap.ToDictionary(kvp => kvp.Key.ToString("D"), kvp => kvp.Value.ToString("D")));

    public static RsvpDto RemapToCanonical(RsvpDto dto, IReadOnlyDictionary<Guid, Guid> reverseMap)
    {
        if (reverseMap.Count == 0) return dto;
        Guid? Map(Guid? localId) => localId.HasValue && reverseMap.TryGetValue(localId.Value, out var canonical) ? canonical : localId;

        var participants = dto.Participants
            .Select(p => p with { GuestId = Map(p.GuestId) })
            .ToList();
        var response = RemapSubmitToCanonical(dto.Response, reverseMap);
        var pending = dto.PendingRequest is null
            ? null
            : dto.PendingRequest with
            {
                Change = RemapSubmitToCanonical(dto.PendingRequest.Change, reverseMap)!,
                ExtraAttendees = dto.PendingRequest.ExtraAttendees?
                    .Select(a => a with { GuestId = Map(a.GuestId) })
                    .ToList()
            };
        return dto with { Participants = participants, Response = response, PendingRequest = pending };
    }

    private static SubmitRsvp? RemapSubmitToCanonical(SubmitRsvp? submit, IReadOnlyDictionary<Guid, Guid> reverseMap)
    {
        if (submit?.Attendees is not { Count: > 0 } attendees) return submit;
        return submit with
        {
            Attendees = attendees
                .Select(a => a.GuestId.HasValue && reverseMap.TryGetValue(a.GuestId.Value, out var canonical)
                    ? a with { GuestId = canonical }
                    : a)
                .ToList()
        };
    }
}
