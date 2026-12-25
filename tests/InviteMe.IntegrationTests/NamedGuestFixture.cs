using System.Net.Http.Json;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Rsvps;

namespace InviteMe.IntegrationTests;

/// <summary>
/// A place belongs to a named person: places without a name are only an allowance the guest may fill in later.
/// Tests that need a party of N people name all N here, so they do not depend on how unnamed places are counted.
/// </summary>
internal static class NamedGuestFixture
{
    private static IEnumerable<string> Others(string name, int people) =>
        Enumerable.Range(2, Math.Max(0, people - 1)).Select(i => $"{name} – người {i}");

    /// <summary>Gives every expected person beyond the recipient a name.</summary>
    internal static CreatePlanningGuest Named(this CreatePlanningGuest guest) =>
        guest.ExpectedPeople < 2 || guest.Companions is not null || guest.Invitations is not null ? guest
            : guest with { Companions = Others(guest.RecipientName, guest.ExpectedPeople).ToArray() };

    /// <summary>Same for an import row; companion lines get row numbers no real line uses.</summary>
    internal static PlanningRow Named(this PlanningRow row) =>
        row.ExpectedPeople is not > 1 || row.Members is not null ? row
            : row with
            {
                Members = Others(row.RecipientName!, row.ExpectedPeople.Value)
                    .Select((name, i) => new PlanningImportMember(row.RowNumber * 1000 + i, name, Side: row.Side, Group: row.Group)).ToArray()
            };

    /// <summary>
    /// An answer for <paramref name="people"/> people as the RSVP form sends it: everybody already on the invitation,
    /// then a name for each extra person.
    /// </summary>
    internal static async Task<SubmitRsvp> AnswerFor(this HttpClient client, string url, int version, string decision, int people,
        string? note = null, string? source = null)
    {
        var current = (await client.GetFromJsonAsync<RsvpDto>(url))!;
        var attendees = current.Participants.Select((p, i) => new RsvpAttendee(p.Id, null, i < people ? decision : "DECLINED"))
            .Concat(Enumerable.Range(1, Math.Max(0, people - current.Participants.Count))
                .Select(i => new RsvpAttendee(null, $"Khách đi thêm {i}", decision))).ToArray();
        return new(version, decision, people, Note: note, Source: source, Attendees: attendees);
    }
}
