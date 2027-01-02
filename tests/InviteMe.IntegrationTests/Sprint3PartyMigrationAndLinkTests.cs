using System.Net;
using System.Net.Http.Json;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Domain.Billing;
using InviteMe.Domain.Guests;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace InviteMe.IntegrationTests;

/// <summary>
/// Sprint 3 (S3.3): Verifies per-reception Party separation and API/DB-level cross-reception write rejection.
/// </summary>
[Trait("Category", "PostgreSQL")]
public sealed class Sprint3PartyMigrationAndLinkTests
{
    [PostgreSqlFact]
    public Task S3_3_CrossReceptionWritesBlockedByApiAndDatabase_AndTransactionRollsBackCleanly() =>
        SchemaV2MigrationTests.InDatabase(async db =>
        {
            await db.Database.MigrateAsync();
            await using var factory = new DatabaseApiFactory(
                db.Database.GetConnectionString()!,
                additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });

            using var owner = await CoHostPermissionTests.SignIn(factory, "s3-cross-write-owner");
            var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "s3-cross-write");
            await PlanApiTests.UseBasicPlan(db, wedding.Id);
            await PlanApiTests.SetReceptionLimit(db, Plan.Basic, 3);

            var recA = await (await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new CreateReception("Tiệc A", MaxCapacity: 100))).Content.ReadFromJsonAsync<ReceptionDto>();
            var recB = await (await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new CreateReception("Tiệc B", MaxCapacity: 100))).Content.ReadFromJsonAsync<ReceptionDto>();

            using var createReq = new HttpRequestMessage(HttpMethod.Post, $"/api/weddings/{wedding.Id}/receptions/{recA!.Id}/guest-planning/guests")
            {
                Content = JsonContent.Create(new CreatePlanningGuest("Trần Quốc Tuấn", Phone: "0909123456", AdditionalGuestLimitOverride: 1))
            };
            createReq.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            var guestA = await (await owner.SendAsync(createReq)).Content.ReadFromJsonAsync<PlanningGuestDto>();
            var partyAId = guestA!.PartyId!.Value;

            // 1. API attempt to allocate Party A onto Reception B MUST fail with 422 CROSS_RECEPTION_PARTY_FORBIDDEN
            var crossApiRes = await owner.PutAsJsonAsync(
                $"/api/weddings/{wedding.Id}/guest-planning/wedding-guests/{partyAId}/additional-guest-allowance",
                new SetAdditionalGuestAllowance(0, 1, recB!.Id));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, crossApiRes.StatusCode);
            Assert.Contains("CROSS_RECEPTION_PARTY_FORBIDDEN", await crossApiRes.Content.ReadAsStringAsync());

            // 2. Direct DB attempt to insert a ReceptionInvitation in RecB referencing Party A MUST be rejected by PostgreSQL trigger/index
            var badInvId = Guid.NewGuid();
            await Assert.ThrowsAsync<PostgresException>(async () =>
            {
                await using var tx = await db.Database.BeginTransactionAsync();
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO inviteme.reception_invitations ("Id", "WeddingId", "WeddingGuestId", "Version", reception_id)
                    VALUES ({badInvId}, {wedding.Id}, {partyAId}, 1, {recB.Id});
                    """);
                await tx.CommitAsync();
            });

            // Verify rollback left 0 partial rows in RecB
            var recBInvCount = await db.Set<ReceptionInvitation>().IgnoreQueryFilters()
                .CountAsync(i => i.WeddingId == wedding.Id && EF.Property<Guid?>(i, "ReceptionId") == recB.Id);
            Assert.Equal(0, recBInvCount);

            // 3. Direct DB attempt to move Party A's reception_id to RecB while its invitation belongs to RecA MUST also be rejected by PostgreSQL!
            await Assert.ThrowsAsync<PostgresException>(async () =>
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE inviteme.parties SET reception_id = {recB.Id} WHERE "Id" = {partyAId};
                    """);
            });
        });
}
