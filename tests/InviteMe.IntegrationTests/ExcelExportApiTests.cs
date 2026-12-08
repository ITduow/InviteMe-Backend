using System.Net;
using System.Net.Http.Json;
using ClosedXML.Excel;
using InviteMe.Application.Features.Gifts;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Guests.Reception;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Application.Features.Weddings.Setup;
using InviteMe.Domain.Guests;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.IntegrationTests;

public sealed class ExcelExportApiTests
{
    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task GiftAndCheckInExcelExportsEnforcePermissionsFilterAndReceptionIsolation() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration:
            new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });

        using var owner = await CoHostPermissionTests.SignIn(factory, "excel-owner");
        using var stranger = await CoHostPermissionTests.SignIn(factory, "excel-stranger");

        var at = DateTimeOffset.UtcNow.AddMonths(3);
        var wedding = await Read<WeddingSetupDto>(await owner.PostAsJsonAsync("/api/weddings",
            new CreateWeddingInput("Excel Export", "excel-export", at, "Hall", "Address", 200, at.AddDays(-7))), HttpStatusCode.Created);

        // Stranger is forbidden; FREE plan is forbidden for GiftExport & Checkin.
        Assert.Equal(HttpStatusCode.Forbidden, (await stranger.GetAsync($"/api/weddings/{wedding.Id}/gifts/export.xlsx")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.GetAsync($"/api/weddings/{wedding.Id}/gifts/export.xlsx")).StatusCode);

        await PlanApiTests.UseBasicPlan(db, wedding.Id);

        // Create a cash gift & verify Gift Excel export
        using (var giftReq = new HttpRequestMessage(HttpMethod.Post, $"/api/weddings/{wedding.Id}/gifts")
        {
            Content = JsonContent.Create(new RecordGift("CASH", 1_500_000, GiverName: "Bác Tư", Message: "Chúc trăm năm"))
        })
        {
            giftReq.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            Assert.Equal(HttpStatusCode.Created, (await owner.SendAsync(giftReq)).StatusCode);
        }

        var giftRes = await owner.GetAsync($"/api/weddings/{wedding.Id}/gifts/export.xlsx");
        Assert.Equal(HttpStatusCode.OK, giftRes.StatusCode);
        Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", giftRes.Content.Headers.ContentType?.MediaType);
        Assert.Equal("SoQuaMung.xlsx", giftRes.Content.Headers.ContentDisposition?.FileNameStar ?? giftRes.Content.Headers.ContentDisposition?.FileName?.Trim('"'));

        var giftBytes = await giftRes.Content.ReadAsByteArrayAsync();
        using (var wb = new XLWorkbook(new MemoryStream(giftBytes)))
        {
            Assert.Equal(1_500_000d, wb.Worksheet("Tổng hợp").Cell(5, 2).GetDouble());
            Assert.Equal("Bác Tư", wb.Worksheet("Sổ quà chi tiết").Cell(5, 1).GetString());
        }

        // Create GROOM & BRIDE receptions with separate guests and verify Check-in Excel isolation
        var groom = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions",
            new CreateReception(Domain.Weddings.WeddingReceptionType.GROOM)), HttpStatusCode.Created);
        var bride = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions",
            new CreateReception(Domain.Weddings.WeddingReceptionType.BRIDE)), HttpStatusCode.Created);

        using var groomGuest = await CreateGuest(owner, wedding.Id, groom.Id, new("Khách Nhà Trai", ExpectedPeople: 2, Side: "GROOM"));
        using var brideGuest = await CreateGuest(owner, wedding.Id, bride.Id, new("Khách Nhà Gái", ExpectedPeople: 1, Side: "BRIDE"));
        Assert.Equal(HttpStatusCode.Created, groomGuest.StatusCode);
        Assert.Equal(HttpStatusCode.Created, brideGuest.StatusCode);

        // Stranger cannot export reception check-in
        Assert.Equal(HttpStatusCode.Forbidden,
            (await stranger.GetAsync($"/api/weddings/{wedding.Id}/receptions/{groom.Id}/guest-planning/check-ins/export.xlsx")).StatusCode);

        var groomCheckInRes = await owner.GetAsync($"/api/weddings/{wedding.Id}/receptions/{groom.Id}/guest-planning/check-ins/export.xlsx");
        Assert.Equal(HttpStatusCode.OK, groomCheckInRes.StatusCode);
        var groomBytes = await groomCheckInRes.Content.ReadAsByteArrayAsync();
        using (var wb = new XLWorkbook(new MemoryStream(groomBytes)))
        {
            var s2 = wb.Worksheet("Danh sách khách");
            Assert.Equal("Khách Nhà Trai", s2.Cell(5, 1).GetString());
            Assert.True(s2.Cell(6, 1).IsEmpty());
        }

        var brideCheckInRes = await owner.GetAsync($"/api/weddings/{wedding.Id}/receptions/{bride.Id}/guest-planning/check-ins/export.xlsx");
        Assert.Equal(HttpStatusCode.OK, brideCheckInRes.StatusCode);
        var brideBytes = await brideCheckInRes.Content.ReadAsByteArrayAsync();
        using (var wb = new XLWorkbook(new MemoryStream(brideBytes)))
        {
            var s2 = wb.Worksheet("Danh sách khách");
            Assert.Equal("Khách Nhà Gái", s2.Cell(5, 1).GetString());
            Assert.True(s2.Cell(6, 1).IsEmpty());
        }
    });

    private static Task<HttpResponseMessage> CreateGuest(HttpClient owner, Guid wedding, Guid reception, CreatePlanningGuest input)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, $"/api/weddings/{wedding}/receptions/{reception}/guest-planning/guests")
        {
            Content = JsonContent.Create(input)
        };
        req.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return owner.SendAsync(req);
    }

    private static async Task<T> Read<T>(HttpResponseMessage response, HttpStatusCode status)
    {
        Assert.True(response.StatusCode == status, $"HTTP {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }
}
