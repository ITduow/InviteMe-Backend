using InviteMe.Domain.Guests;
using InviteMe.Infrastructure.Persistence;

namespace InviteMe.IntegrationTests;

// Guest Planning v2 rows written straight to the database, for tests that need guests but do not test the import API.
internal static class PlanningTestData
{
    // Each guest gets one place filled by one named member.
    internal static async Task<ReceptionInvitation[]> Guests(InviteMeDbContext db, Guid weddingId, string attendance, params string[] names)
    {
        var guests = names.Select((name, i) => new ReceptionInvitation
        {
            Id = Guid.NewGuid(), WeddingId = weddingId, RecipientName = name
        }).ToArray();
        foreach (var guest in guests)
        {
            var party = guest.Party!;
            guest.PartyId = party.Id;
            guest.Members.Add(new Guest { Id = Guid.NewGuid(), WeddingId = weddingId, PartyId = party.Id,
                ReceptionInvitationId = guest.Id, InvitationOrder = 1, FullName = guest.RecipientName,
                AttendanceStatus = attendance == "CONFIRMED" ? "ATTENDING" : attendance });
            db.Add(guest);
        }
        await db.SaveChangesAsync();
        return guests;
    }
    internal static void AddNamedMembers(InviteMeDbContext db, ReceptionInvitation invitation, int total, string attendance)
    {
        for (var position = invitation.Members.Count + 1; position <= total; position++)
            db.Add(new Guest { Id = Guid.NewGuid(), WeddingId = invitation.WeddingId, PartyId = invitation.PartyId,
                ReceptionInvitationId = invitation.Id, InvitationOrder = position, FullName = $"{invitation.RecipientName} {position}",
                AttendanceStatus = attendance, Side = invitation.Side, Group = invitation.Group ?? GuestGroupKind.OTHER });
    }
}
