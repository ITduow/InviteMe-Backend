using System.Net;
using System.Net.Http.Json;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.IntegrationTests;

public sealed class ReceptionManagementApiTests
{
    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task CreateSavesInformationAtomicallyAndRejectsInvalidInformation() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration:
            new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "reception-create-information");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "create-information");
        var path = $"/api/weddings/{wedding.Id}/receptions";
        var start = new DateTimeOffset(2027, 6, 18, 11, 0, 0, TimeSpan.Zero);
        var input = new CreateReception("Tiệc ở quê", start, start.AddHours(3),
            "Asia/Ho_Chi_Minh", "Groom hall", "Groom address", start.AddDays(-7), 150,
            InvitationTitle: "Lễ Vu Quy", WelcomeAt: start.AddMinutes(-30), MapUrl: "https://maps.example.test/da-nang");
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync(path, input with { Name = "   " })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync(path, input with { Name = new string('Đ', 121) })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync(path, input with { WelcomeAt = start.AddMinutes(10) })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync(path, input with { MapUrl = "javascript:alert(1)" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync(path, input with { Timezone = "invalid/timezone" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync(path, input with { EndsAt = start.AddHours(-1) })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync(path, input with { RsvpDeadline = start.AddDays(1) })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync(path, input with { MaxCapacity = 0 })).StatusCode);
        Assert.Empty(await db.Set<WeddingReception>().ToListAsync());
        var response = await owner.PostAsJsonAsync(path, input);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var saved = (await response.Content.ReadFromJsonAsync<ReceptionDto>())!;
        Assert.Equal("Tiệc ở quê", saved.Name);
        Assert.Equal("Lễ Vu Quy", saved.InvitationTitle);
        Assert.False(saved.UsesNameAsInvitationTitle);
        Assert.Equal(input.WelcomeAt, saved.WelcomeAt);
        Assert.Equal(input.MapUrl, saved.MapUrl);
        Assert.Equal(input.StartsAt, saved.StartsAt);
        Assert.Equal(input.EndsAt, saved.EndsAt);
        Assert.Equal(input.Timezone, saved.Timezone);
        Assert.Equal(input.VenueName, saved.VenueName);
        Assert.Equal(input.VenueAddress, saved.VenueAddress);
        Assert.Equal(input.RsvpDeadline, saved.RsvpDeadline);
        Assert.Equal(input.MaxCapacity, saved.MaxCapacity);
        var stored = await db.Set<WeddingReception>().AsNoTracking().SingleAsync();
        Assert.Equal(saved.Id, stored.Id);
        Assert.Equal("Tiệc ở quê", stored.Name);
        Assert.Equal("Lễ Vu Quy", stored.InvitationTitle);
        Assert.Equal(input.VenueName, stored.VenueName);
        Assert.Equal(input.StartsAt, stored.StartsAt);
        // Duplicate reception names are allowed in A+ as long as plan reception quota permits!
        var duplicateNamed = await owner.PostAsJsonAsync(path, input);
        Assert.Equal(HttpStatusCode.Created, duplicateNamed.StatusCode);
        var secondSaved = (await duplicateNamed.Content.ReadFromJsonAsync<ReceptionDto>())!;
        Assert.NotEqual(saved.Id, secondSaved.Id);
        Assert.Equal("Tiệc ở quê", secondSaved.Name);
        Assert.Equal(2, await db.Set<WeddingReception>().CountAsync());
    });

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
        Assert.Equal(HttpStatusCode.Forbidden, (await outsider.PostAsJsonAsync(path, new CreateReception("Tiệc nhà trai"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync(path, new CreateReception("   "))).StatusCode);
        // Switch to Free plan (1 reception limit) to verify concurrent N+1 quota serialization under wedding lock.
        var freePlanId = await db.Set<InviteMe.Domain.Billing.Plan>().Where(p => p.Code == InviteMe.Domain.Billing.Plan.Free).Select(p => p.Id).SingleAsync();
        db.Add(InviteMe.Domain.Billing.Subscription.ForWedding(wedding.OwnerUserId, freePlanId, wedding.Id, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
        var raced = await Task.WhenAll(owner.PostAsJsonAsync(path, new CreateReception("Tiệc bạn bè", MaxCapacity: 30)),
            owner.PostAsJsonAsync(path, new CreateReception("Tiệc bạn bè", MaxCapacity: 30)));
        Assert.Single(raced, x => x.StatusCode == HttpStatusCode.Created);
        Assert.Single(raced, x => x.StatusCode == HttpStatusCode.Forbidden);
        var groom = (await raced.Single(x => x.StatusCode == HttpStatusCode.Created).Content.ReadFromJsonAsync<ReceptionDto>())!;
        var input = new UpdateReception(groom.Version, "Tiệc bạn bè TP.HCM", DateTimeOffset.UtcNow.AddDays(20), null, "Asia/Ho_Chi_Minh",
            "Groom hall", "Groom address", DateTimeOffset.UtcNow.AddDays(10), 40);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PutAsJsonAsync(path + $"/{groom.Id}", input with { Timezone = "invalid/timezone" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await outsider.PutAsJsonAsync(path + $"/{groom.Id}", input)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await outsider.PutAsJsonAsync($"/api/weddings/{other.Id}/receptions/{groom.Id}", input)).StatusCode);
        var saved = await owner.PutAsJsonAsync(path + $"/{groom.Id}", input);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal("Tiệc bạn bè TP.HCM", (await saved.Content.ReadFromJsonAsync<ReceptionDto>())!.Name);
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PutAsJsonAsync(path + $"/{groom.Id}", input)).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await owner.DeleteAsync(path + $"/{groom.Id}")).StatusCode);
        Assert.Equal(WeddingReceptionStatus.ACTIVE, (await db.Set<WeddingReception>().AsNoTracking().SingleAsync()).Status);
        Assert.Empty(await db.Set<ReceptionDeletionOperation>().ToListAsync());
        Assert.Empty(await db.Set<ReceptionDeletionOutboxMessage>().ToListAsync());
        Assert.Equal(0, await db.Set<InviteMe.Domain.Guests.ReceptionInvitation>().CountAsync());
        Assert.True(await db.Weddings.AnyAsync(x => x.Id == wedding.Id));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task RolloutCanBeExplicitlyDisabledWithoutWritingRows() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration:
            new Dictionary<string, string?> { ["MultiReception:Enabled"] = "false" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "reception-disabled-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "reception-disabled");
        var path = $"/api/weddings/{wedding.Id}/receptions";
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.PostAsJsonAsync(path, new CreateReception("Tiệc nhà trai"))).StatusCode);
        Assert.Empty(await db.Set<WeddingReception>().ToListAsync());
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task ReceptionManagementIsEnabledWithoutRolloutConfiguration() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        // Null removes the factory's legacy-scope false override and exercises the production default.
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration:
            new Dictionary<string, string?> { ["MultiReception:Enabled"] = null });
        using var owner = await CoHostPermissionTests.SignIn(factory, "reception-default-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "reception-default");
        var path = $"/api/weddings/{wedding.Id}/receptions";
        Assert.Empty((await owner.GetFromJsonAsync<ReceptionDto[]>(path))!);
        var response = await owner.PostAsJsonAsync(path, new CreateReception("Tiệc nhà trai"));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var reception = (await response.Content.ReadFromJsonAsync<ReceptionDto>())!;
        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync(path + $"/{reception.Id}/guest-planning/seating-plan/publication")).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await owner.DeleteAsync(path + $"/{reception.Id}")).StatusCode);
        Assert.Empty(await db.Set<ReceptionDeletionOperation>().ToListAsync());
    });
}
