using System.Net.Http.Json;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Domain.Guests;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.IntegrationTests;

[Trait("Category", "PostgreSQL")]
public sealed class InvitationGuestCardinalityTests
{
    [PostgreSqlFact]
    public Task ReinvitingBeforeRsvpKeepsTheGuestIdButCreatesAnotherInvitation() =>
        SchemaV2MigrationTests.InDatabase(async db =>
        {
            await db.Database.MigrateAsync();
            await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!,
                additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
            using var owner = await CoHostPermissionTests.SignIn(factory, "invitation-guest-cardinality");
            var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "invitation-guest-cardinality");
            var reception = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions",
                new CreateReception("Tiệc Vu Quy", MaxCapacity: 10)));
            var planning = $"/api/weddings/{wedding.Id}/receptions/{reception.Id}/guest-planning";

            using var create = new HttpRequestMessage(HttpMethod.Post, planning + "/guests")
            { Content = JsonContent.Create(new CreatePlanningGuest("Nguyễn Thanh An", ExpectedPeople: 1)) };
            create.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            var invitation = await Read<PlanningGuestDto>(await owner.SendAsync(create));
            var original = await db.Set<Guest>().AsNoTracking().SingleAsync(p => p.ReceptionInvitationId == invitation.Id);
            var party = planning + $"/wedding-guests/{original.PartyId}";
            await Read<WeddingGuestRowDto>(await owner.PutAsJsonAsync(party + "/receptions", new SetWeddingGuestReceptions([])));
            await Read<WeddingGuestRowDto>(await owner.PutAsJsonAsync(party + "/member-reception",
                new ToggleMemberReception(original.Id.ToString(), reception.Id, Invited: true)));
            var history = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking().Where(i => i.PartyId == original.PartyId).ToListAsync();
            var archived = Assert.Single(history, i => i.ArchivedAt != null);
            var active = Assert.Single(history, i => i.ArchivedAt == null);
            Assert.Equal(invitation.Id, archived.Id);
            Assert.NotEqual(archived.Id, active.Id);
            Assert.Equal(active.Id, (await db.Set<Guest>().AsNoTracking().SingleAsync(p => p.Id == original.Id)).ReceptionInvitationId);
        });

    private static async Task<T> Read<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }
}
