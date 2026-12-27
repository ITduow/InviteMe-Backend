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
            var party = planning + $"/wedding-guests/{original.ReceptionInvitationId}";
            await Read<WeddingGuestRowDto>(await owner.PutAsJsonAsync(party + "/receptions", new SetWeddingGuestReceptions([])));
            var archived = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking().SingleAsync(i => i.Id == invitation.Id);
            Assert.NotNull(archived.ArchivedAt);
            Assert.Equal(invitation.Id, (await db.Set<Guest>().AsNoTracking().SingleAsync(p => p.Id == original.Id)).ReceptionInvitationId);
            // Under consolidated ReceptionInvitation model (Option B), re-inviting an archived invitation is done via Restore.
            var restored = await owner.PostAsync(planning + $"/guests/{invitation.Id}/restore?expectedVersion={archived.Version}", null);
            Assert.True(restored.IsSuccessStatusCode, await restored.Content.ReadAsStringAsync());
            var active = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking().SingleAsync(i => i.Id == invitation.Id);
            Assert.Null(active.ArchivedAt);
            Assert.Equal(active.Id, (await db.Set<Guest>().AsNoTracking().SingleAsync(p => p.Id == original.Id)).ReceptionInvitationId);
        });

    private static async Task<T> Read<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }
}
