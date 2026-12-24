using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using InviteMe.Application.Features.Invitations.PrintDesigns;
using InviteMe.Domain.Audit;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.IntegrationTests;

public sealed class PrintTemplateApiTests
{
    private const string Admin = "/api/admin/print-templates";
    private const string Flat = "/api/print-templates?cardType=FLAT&size=120x170";

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task CouplesOnlySeeWhatTheAdministratorPublished() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!);
        using var admin = await AdminManagementApiTests.RegisterAndPromote(factory, db, "print-template-editor");
        using var ordinary = await CoHostPermissionTests.SignIn(factory, "print-template-couple");
        using var guest = factory.CreateHttpsClient();

        // The shipped templates are ready in every size, also before signing in.
        foreach (var format in PrintCardFormat.All)
            Assert.Equal(4, (await Public(guest, $"/api/print-templates?cardType={format.CardType}&size={format.Size}")).Count);
        Assert.Equal(HttpStatusCode.BadRequest, (await guest.GetAsync("/api/print-templates?cardType=FLAT&size=1x1")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await ordinary.GetAsync(Admin)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await guest.GetAsync(Admin)).StatusCode);

        // A copy starts hidden.
        var source = (await admin.GetFromJsonAsync<List<PrintTemplateSummaryDto>>(Admin))![0];
        Assert.Equal((true, 1, false, 8), (source.IsVisible, source.PublishedVersion, source.HasUnpublishedChanges, source.LayoutCount));
        var created = await Read(await admin.PostAsJsonAsync(Admin, new CreatePrintTemplate("Mẫu Đỏ của tôi", source.Id, null)), HttpStatusCode.Created);
        Assert.StartsWith("mau-do-cua-toi-", created.Slug);
        Assert.Equal((false, 0, 8), (created.IsVisible, created.PublishedVersion, created.Layouts.Count));
        var path = $"{Admin}/{created.Id}";
        Assert.Equal("PRINT_TEMPLATE_NOT_PUBLISHED", await Code(await admin.PutAsJsonAsync(path + "/visibility", new SetPrintTemplateVisibility(true)), HttpStatusCode.UnprocessableEntity));
        Assert.DoesNotContain(await Public(guest, Flat), x => x.Id == created.Id);
        var published = await Read(await admin.PostAsync(path + "/publish", null));
        Assert.Contains(await Public(guest, Flat), x => x.Id == created.Id);

        // Saving one size keeps the others and stays a draft until it is published again.
        var changed = Card("#123456");
        Assert.Equal("PRINT_TEMPLATE_CONFLICT", await Code(await admin.PutAsJsonAsync(path, new SavePrintTemplate("Mẫu mới", [changed], created.Version)), HttpStatusCode.Conflict));
        var saved = await Read(await admin.PutAsJsonAsync(path, new SavePrintTemplate("Mẫu mới", [changed], published.Version)));
        Assert.Equal((8, true), (saved.Layouts.Count, saved.HasUnpublishedChanges));
        var seen = (await Public(guest, Flat)).Single(x => x.Id == created.Id);
        Assert.Equal("Mẫu Đỏ của tôi", seen.Name);
        Assert.DoesNotContain("#123456", seen.Document.GetRawText());
        await Read(await admin.PostAsync(path + "/publish", null));
        seen = (await Public(guest, Flat)).Single(x => x.Id == created.Id);
        Assert.Equal("Mẫu mới", seen.Name);
        Assert.Contains("#123456", seen.Document.GetRawText());

        // Unusable layouts and private pictures never reach the catalogue.
        Assert.Equal("PRINT_TEMPLATE_INVALID", await Code(await admin.PutAsJsonAsync(path, new SavePrintTemplate(" ", [changed], saved.Version + 1)), HttpStatusCode.BadRequest));
        Assert.Equal("PRINT_TEMPLATE_MEDIA_NOT_SHARED", await Code(await admin.PutAsJsonAsync(path, new SavePrintTemplate("Mẫu mới", [Card("#123456", image: "https://example.test/a.png")], saved.Version + 1)), HttpStatusCode.BadRequest));
        await Read(await admin.PutAsJsonAsync(path, new SavePrintTemplate("Mẫu mới", [Card("#654321", code: false)], saved.Version + 1)));
        Assert.Equal("PRINT_TEMPLATE_HAS_ISSUES", await Code(await admin.PostAsync(path + "/publish", null), HttpStatusCode.UnprocessableEntity));
        Assert.Contains("#123456", (await Public(guest, Flat)).Single(x => x.Id == created.Id).Document.GetRawText());

        // Pictures uploaded for a template are public and accepted in it.
        using var form = new MultipartFormDataContent();
        var png = new ByteArrayContent(Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="));
        png.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(png, "file", "hoa.png");
        var upload = await admin.PostAsync(path + "/assets", form);
        Assert.Equal(HttpStatusCode.OK, upload.StatusCode);
        var src = JsonNode.Parse(await upload.Content.ReadAsStringAsync())!["src"]!.GetValue<string>();
        Assert.Equal(HttpStatusCode.OK, (await guest.GetAsync(src)).StatusCode);
        await Read(await admin.PutAsJsonAsync(path, new SavePrintTemplate("Mẫu mới", [Card("#123456", image: src)], saved.Version + 2)));

        // Hiding takes it away from couples, every change is logged.
        await Read(await admin.PutAsJsonAsync(path + "/visibility", new SetPrintTemplateVisibility(false)));
        Assert.DoesNotContain(await Public(guest, Flat), x => x.Id == created.Id);
        var actions = await db.Set<AuditLog>().AsNoTracking().Where(x => x.EntityId == created.Id).Select(x => x.Action).ToListAsync();
        Assert.Equal(["PRINT_TEMPLATE_CREATED", "PRINT_TEMPLATE_PUBLISHED", "PRINT_TEMPLATE_UPDATED", "PRINT_TEMPLATE_VISIBILITY_CHANGED"], actions.Distinct().Order());
    });

    private static JsonElement Card(string colour, bool code = true, string? image = null)
    {
        static JsonObject Item(string id, string type, double y, double height, double width = 100) =>
            new() { ["id"] = id, ["type"] = type, ["x"] = 10, ["y"] = y, ["width"] = width, ["height"] = height };
        var name = Item("name", "guestName", 10, 15);
        name["color"] = colour;
        var items = new JsonArray(name);
        if (code) items.Add(Item("qr", "checkInQr", 100, 36, 30));
        if (image is not null) { var picture = Item("pic", "image", 40, 40); picture["src"] = image; items.Add(picture); }
        JsonObject Side(JsonArray content) => new() { ["background"] = new JsonObject { ["color"] = "#ffffff" }, ["items"] = content };
        return JsonSerializer.SerializeToElement(new JsonObject
        {
            ["version"] = 1, ["cardType"] = "FLAT", ["size"] = "120x170",
            ["sides"] = new JsonObject { ["shared"] = Side([]), ["personal"] = Side(items) }
        });
    }

    private static async Task<List<PublicPrintTemplateDto>> Public(HttpClient client, string path) =>
        (await client.GetFromJsonAsync<List<PublicPrintTemplateDto>>(path))!;

    private static async Task<PrintTemplateDto> Read(HttpResponseMessage response, HttpStatusCode expected = HttpStatusCode.OK)
    {
        Assert.True(response.StatusCode == expected, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<PrintTemplateDto>())!;
    }

    private static async Task<string?> Code(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, body);
        return JsonNode.Parse(body)?["code"]?.GetValue<string>();
    }
}
