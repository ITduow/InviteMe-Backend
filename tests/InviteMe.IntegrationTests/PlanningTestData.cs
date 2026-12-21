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
            Id = Guid.NewGuid(), WeddingId = weddingId, RecipientName = name, ExpectedPeople = 1
        }).ToArray();
        foreach (var guest in guests)
        {
            var slot = guest.Slots.Single();
            slot.Register("MEMBER"); slot.AttendanceStatus = attendance == "CONFIRMED" ? "ATTENDING" : attendance;
            db.Add(guest);
        }
        await db.SaveChangesAsync();
        return guests;
    }
}
