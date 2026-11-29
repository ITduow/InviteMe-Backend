using System.Net;
using System.Net.Http.Json;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.IntegrationTests;

public sealed class ReceptionManagementApiTests
{
    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task ManagementChecksOwnershipVersionAndKeepsDeletionClosed() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration:
            new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "reception-management-owner");
        using var outsider = await CoHostPermissionTests.SignIn(factory, "reception-management-other");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "management-first");
        var other = await CoHostPermissionTests.CreateWedding(db, outsider, "management-other");
        var path = $"/api/weddings/{wedding.Id}/receptions";
        Assert.Empty((await owner.GetFromJsonAsync<ReceptionDto[]>(path))!);
        Assert.Equal(HttpStatusCode.Forbidden, (await outsider.PostAsJsonAsync(path, new CreateReception(WeddingReceptionType.GROOM))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync(path, new CreateReception(WeddingReceptionType.UNCLASSIFIED))).StatusCode);
        var raced = await Task.WhenAll(owner.PostAsJsonAsync(path, new { type = "GROOM" }),
            owner.PostAsJsonAsync(path, new { type = "GROOM" }));
        Assert.Single(raced, x => x.StatusCode == HttpStatusCode.Created);
        Assert.Single(raced, x => x.StatusCode == HttpStatusCode.Conflict);
        var groom = (await raced.Single(x => x.StatusCode == HttpStatusCode.Created).Content.ReadFromJsonAsync<ReceptionDto>())!;
        var input = new UpdateReception(groom.Version, DateTimeOffset.UtcNow.AddDays(20), null, "Asia/Ho_Chi_Minh",
            "Groom hall", "Groom address", DateTimeOffset.UtcNow.AddDays(10), 150);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PutAsJsonAsync(path + $"/{groom.Id}", input with { Timezone = "invalid/timezone" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await outsider.PutAsJsonAsync(path + $"/{groom.Id}", input)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await outsider.PutAsJsonAsync($"/api/weddings/{other.Id}/receptions/{groom.Id}", input)).StatusCode);
        var saved = await owner.PutAsJsonAsync(path + $"/{groom.Id}", input);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PutAsJsonAsync(path + $"/{groom.Id}", input)).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await owner.DeleteAsync(path + $"/{groom.Id}")).StatusCode);
        Assert.Equal(WeddingReceptionStatus.ACTIVE, (await db.Set<WeddingReception>().AsNoTracking().SingleAsync()).Status);
        Assert.Empty(await db.Set<ReceptionDeletionOperation>().ToListAsync());
        Assert.Empty(await db.Set<ReceptionDeletionOutboxMessage>().ToListAsync());
        Assert.Equal(0, await db.Set<InviteMe.Domain.Guests.PlanningGuest>().CountAsync());
        Assert.True(await db.Weddings.AnyAsync(x => x.Id == wedding.Id));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task RolloutIsDisabledByDefaultWithoutWritingRows() => CoHostPermissionTests.WithApi(async (db, factory) =>
    {
        using var owner = await CoHostPermissionTests.SignIn(factory, "reception-disabled-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "reception-disabled");
        var path = $"/api/weddings/{wedding.Id}/receptions";
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.PostAsJsonAsync(path, new CreateReception(WeddingReceptionType.GROOM))).StatusCode);
        Assert.Empty(await db.Set<WeddingReception>().ToListAsync());
    });
}
