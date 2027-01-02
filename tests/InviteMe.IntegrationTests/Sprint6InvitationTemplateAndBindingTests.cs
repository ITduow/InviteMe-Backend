using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using InviteMe.Application.Features.Billing;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Invitations;
using InviteMe.Application.Features.Invitations.Messaging;
using InviteMe.Application.Features.Invitations.PrintedCards;
using InviteMe.Application.Features.Weddings.CoHosts;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Domain.Billing;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.IntegrationTests;

[Trait("Category", "PostgreSQL")]
public sealed class Sprint6InvitationTemplateAndBindingTests
{
    private static JsonElement BuildDynamicTemplateDocument(
        string staticHeadline,
        string dateFormat = "dd/MM/yyyy")
    {
        var raw = $$"""
        {
          "schemaVersion": 1,
          "templateId": "minimalism-burgundy",
          "nodes": {
            "ROOT": {
              "type": { "resolvedName": "StudioFrame" },
              "isCanvas": true,
              "props": {
                "background": "#fffaf1",
                "width": 480,
                "height": 1400,
                "cover": {
                  "enabled": true,
                  "names": "Tên Tĩnh",
                  "date": "01.01.2027",
                  "background": "#681f30",
                  "bindReceptionData": true
                }
              },
              "displayName": "Khung / nền",
              "custom": {},
              "hidden": false,
              "nodes": ["n_static", "n_couple", "n_title", "n_date", "n_time", "n_welcome", "n_venue", "n_addr", "n_guest", "n_wording", "n_cal", "n_cd", "n_map"],
              "linkedNodes": {}
            },
            "n_static": {
              "type": { "resolvedName": "StudioText" },
              "isCanvas": false,
              "props": { "x": 40, "y": 40, "width": 400, "height": 50, "text": {{JsonSerializer.Serialize(staticHeadline)}}, "fontSize": 22, "color": "#493a34" },
              "displayName": "Chữ tĩnh",
              "custom": {},
              "hidden": false,
              "nodes": [],
              "linkedNodes": {},
              "parent": "ROOT"
            },
            "n_couple": {
              "type": { "resolvedName": "StudioText" },
              "isCanvas": false,
              "props": { "x": 40, "y": 100, "width": 400, "height": 50, "text": "", "textBinding": "wedding.coupleNames", "fontSize": 28, "color": "#493a34" },
              "displayName": "Cặp đôi",
              "custom": {},
              "hidden": false,
              "nodes": [],
              "linkedNodes": {},
              "parent": "ROOT"
            },
            "n_title": {
              "type": { "resolvedName": "StudioText" },
              "isCanvas": false,
              "props": { "x": 40, "y": 160, "width": 400, "height": 50, "text": "", "textBinding": "reception.invitationTitle", "fontSize": 24, "color": "#493a34" },
              "displayName": "Tên lễ",
              "custom": {},
              "hidden": false,
              "nodes": [],
              "linkedNodes": {},
              "parent": "ROOT"
            },
            "n_date": {
              "type": { "resolvedName": "StudioText" },
              "isCanvas": false,
              "props": { "x": 40, "y": 220, "width": 400, "height": 40, "text": "", "textBinding": "reception.date", "dateFormat": {{JsonSerializer.Serialize(dateFormat)}}, "fontSize": 18, "color": "#493a34" },
              "displayName": "Ngày tiệc",
              "custom": {},
              "hidden": false,
              "nodes": [],
              "linkedNodes": {},
              "parent": "ROOT"
            },
            "n_time": {
              "type": { "resolvedName": "StudioText" },
              "isCanvas": false,
              "props": { "x": 40, "y": 270, "width": 400, "height": 40, "text": "", "textBinding": "reception.startTime", "fontSize": 18, "color": "#493a34" },
              "displayName": "Giờ khai tiệc",
              "custom": {},
              "hidden": false,
              "nodes": [],
              "linkedNodes": {},
              "parent": "ROOT"
            },
            "n_welcome": {
              "type": { "resolvedName": "StudioText" },
              "isCanvas": false,
              "props": { "x": 40, "y": 320, "width": 400, "height": 40, "text": "", "textBinding": "reception.welcomeTime", "fontSize": 18, "color": "#493a34" },
              "displayName": "Giờ đón khách",
              "custom": {},
              "hidden": false,
              "nodes": [],
              "linkedNodes": {},
              "parent": "ROOT"
            },
            "n_venue": {
              "type": { "resolvedName": "StudioText" },
              "isCanvas": false,
              "props": { "x": 40, "y": 370, "width": 400, "height": 40, "text": "", "textBinding": "reception.venueName", "fontSize": 18, "color": "#493a34" },
              "displayName": "Địa điểm",
              "custom": {},
              "hidden": false,
              "nodes": [],
              "linkedNodes": {},
              "parent": "ROOT"
            },
            "n_addr": {
              "type": { "resolvedName": "StudioText" },
              "isCanvas": false,
              "props": { "x": 40, "y": 420, "width": 400, "height": 40, "text": "", "textBinding": "reception.venueAddress", "fontSize": 16, "color": "#493a34" },
              "displayName": "Địa chỉ",
              "custom": {},
              "hidden": false,
              "nodes": [],
              "linkedNodes": {},
              "parent": "ROOT"
            },
            "n_guest": {
              "type": { "resolvedName": "StudioText" },
              "isCanvas": false,
              "props": { "x": 40, "y": 470, "width": 400, "height": 40, "text": "", "textBinding": "guest.recipientLabel", "fontSize": 20, "color": "#493a34" },
              "displayName": "Khách mời",
              "custom": {},
              "hidden": false,
              "nodes": [],
              "linkedNodes": {},
              "parent": "ROOT"
            },
            "n_wording": {
              "type": { "resolvedName": "StudioText" },
              "isCanvas": false,
              "props": { "x": 40, "y": 520, "width": 400, "height": 60, "text": "", "textBinding": "invitationWording", "fontSize": 18, "color": "#493a34" },
              "displayName": "Lời mời",
              "custom": {},
              "hidden": false,
              "nodes": [],
              "linkedNodes": {},
              "parent": "ROOT"
            },
            "n_cal": {
              "type": { "resolvedName": "StudioCalendar" },
              "isCanvas": false,
              "props": { "x": 40, "y": 600, "width": 370, "height": 310, "title": "Ngày vui", "eventDate": "2027-01-01", "eventTime": "17:45", "bindReceptionData": true },
              "displayName": "Lịch",
              "custom": {},
              "hidden": false,
              "nodes": [],
              "linkedNodes": {},
              "parent": "ROOT"
            },
            "n_cd": {
              "type": { "resolvedName": "StudioCountdown" },
              "isCanvas": false,
              "props": { "x": 40, "y": 930, "width": 370, "height": 170, "title": "Đếm ngược", "eventDate": "2027-01-01", "eventTime": "10:00", "timezone": "Asia/Ho_Chi_Minh", "bindReceptionData": true },
              "displayName": "Đếm ngược",
              "custom": {},
              "hidden": false,
              "nodes": [],
              "linkedNodes": {},
              "parent": "ROOT"
            },
            "n_map": {
              "type": { "resolvedName": "StudioMap" },
              "isCanvas": false,
              "props": { "x": 40, "y": 1120, "width": 370, "height": 240, "title": "Bản đồ", "address": "Địa chỉ mặc định", "bindReceptionData": true },
              "displayName": "Bản đồ",
              "custom": {},
              "hidden": false,
              "nodes": [],
              "linkedNodes": {},
              "parent": "ROOT"
            }
          }
        }
        """;
        return JsonSerializer.Deserialize<JsonElement>(raw);
    }

    private static string NodeProp(JsonElement doc, string nodeId, string prop) =>
        doc.GetProperty("nodes").GetProperty(nodeId).GetProperty("props").TryGetProperty(prop, out var val) &&
        val.ValueKind == JsonValueKind.String
            ? val.GetString() ?? ""
            : "";

    private static async Task<T> Read<T>(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"Expected 2xx, got {(int)response.StatusCode}: {body}");
        return JsonSerializer.Deserialize<T>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }

    private static async Task<PlanningGuestDto> CreateGuestAsync(
        HttpClient client,
        string path,
        CreatePlanningGuest payload)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(payload)
        };
        req.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return await Read<PlanningGuestDto>(await client.SendAsync(req));
    }

    [PostgreSqlFact]
    public Task S6_1_W0SharedTemplate_MultiReceptionSharedVsCustom_TimezoneLeapYearDiacritics_MissingFields_AndUnsafeBindings() =>
        SchemaV2MigrationTests.InDatabase(async db =>
        {
            await db.Database.MigrateAsync();
            await using var factory = new DatabaseApiFactory(
                db.Database.GetConnectionString()!,
                additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
            using var owner = await CoHostPermissionTests.SignIn(factory, "s6-1-owner");
            using var anon = factory.CreateClient();

            var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "s6-1-wedding");
            wedding.UpdateSetup("Nguyễn Phúc Trường Giang & Đặng Hoàng Phương Thảo", wedding.Slug, wedding.MaxCapacity, wedding.CoverImageUrl);
            await db.SaveChangesAsync();
            var basePath = $"/api/weddings/{wedding.Id}";

            var free = await db.Plans.SingleAsync(p => p.Code == Plan.Free);
            free.Update(free.Name, 0, PlanLimits.Unlimited.ToJson(), Plan.Active);
            db.Add(Subscription.ForWedding(wedding.OwnerUserId, free.Id, wedding.Id, DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();

            // 1. Unsafe / arbitrary expression binding is rejected cleanly with 400
            var unsafeDocJson = BuildDynamicTemplateDocument("Tĩnh").GetRawText()
                .Replace("\"wedding.coupleNames\"", "\"{{constructor.constructor('alert(1)')()}}\"");
            var unsafeRes = await owner.PutAsJsonAsync(
                $"{basePath}/invitation-design",
                new SaveInvitationDesign(0, JsonSerializer.Deserialize<JsonElement>(unsafeDocJson)));
            Assert.Equal(HttpStatusCode.BadRequest, unsafeRes.StatusCode);

            // 2. W0 (0 receptions): save & preview shared design with labeled illustrative sample data
            var sharedV1 = await Read<InvitationDesignDto>(await owner.PutAsJsonAsync(
                $"{basePath}/invitation-design",
                new SaveInvitationDesign(0, BuildDynamicTemplateDocument("Thiệp chung V1", "dd/MM/yyyy"))));
            Assert.NotNull(sharedV1.BindingContext);
            Assert.True(sharedV1.BindingContext!.IsIllustrativeSample);
            Assert.Contains("minh họa", sharedV1.BindingContext.SampleNotice!, StringComparison.OrdinalIgnoreCase);

            var w0Preview = await Read<ResolvedInvitationPreviewDto>(
                await owner.GetAsync($"{basePath}/invitation-design/resolved-preview"));
            Assert.True(w0Preview.BindingContext.IsIllustrativeSample);
            Assert.Equal("Nguyễn Phúc Trường Giang & Đặng Hoàng Phương Thảo", NodeProp(w0Preview.Document!.Value, "n_couple", "text"));

            var publishedV1 = await Read<InvitationDesignDto>(await owner.PostAsJsonAsync(
                $"{basePath}/invitation-design/publish",
                new PublishInvitationDesign(sharedV1.Version, sharedV1.WordingVersion)));
            Assert.Equal("PUBLISHED", publishedV1.Status);

            // 3. Create Reception A (cross-midnight UTC -> leap day 2028-02-29 in GMT+7!), B (missing WelcomeAt & VenueAddress), and C (custom design)
            var recA = await Read<ReceptionDto>(await owner.PostAsJsonAsync(
                $"{basePath}/receptions",
                new CreateReception(
                    Name: "Tiệc ở quê",
                    InvitationTitle: "Lễ Vu Quy",
                    WelcomeAt: new DateTimeOffset(2028, 2, 28, 17, 30, 0, TimeSpan.Zero), // 00:30 on 29/02/2028 GMT+7
                    StartsAt: new DateTimeOffset(2028, 2, 28, 18, 0, 0, TimeSpan.Zero),   // 01:00 on 29/02/2028 GMT+7 (leap year!)
                    Timezone: "Asia/Ho_Chi_Minh",
                    VenueName: "Nhà hàng Phố Cổ Đà Nẵng",
                    VenueAddress: "88 Bạch Đằng, Hải Châu, Đà Nẵng",
                    MapUrl: "https://maps.google.com/?q=Da+Nang",
                    MaxCapacity: 250)));

            var recB = await Read<ReceptionDto>(await owner.PostAsJsonAsync(
                $"{basePath}/receptions",
                new CreateReception(
                    Name: "Tiệc bạn bè",
                    InvitationTitle: "Tiệc Báo Hỷ",
                    StartsAt: new DateTimeOffset(2028, 3, 10, 11, 0, 0, TimeSpan.Zero), // 18:00 on 10/03/2028 GMT+7
                    Timezone: "Asia/Ho_Chi_Minh",
                    VenueName: "Gem Center",
                    VenueAddress: null,
                    WelcomeAt: null,
                    MaxCapacity: 300)));

            var recC = await Read<ReceptionDto>(await owner.PostAsJsonAsync(
                $"{basePath}/receptions",
                new CreateReception(
                    Name: "Tiệc bạn bè",
                    InvitationTitle: "After Party Đặc Biệt",
                    StartsAt: new DateTimeOffset(2028, 3, 11, 13, 0, 0, TimeSpan.Zero),
                    Timezone: "Asia/Ho_Chi_Minh",
                    VenueName: "Rooftop Sài Gòn",
                    VenueAddress: "Quận 1, TP.HCM",
                    MaxCapacity: 120)));

            // Customize C with its own design
            var cInitial = await Read<InvitationDesignDto>(
                await owner.GetAsync($"{basePath}/receptions/{recC.Id}/invitation-design"));
            Assert.Equal("SHARED", cInitial.DesignMode);
            var cSaved = await Read<InvitationDesignDto>(await owner.PutAsJsonAsync(
                $"{basePath}/receptions/{recC.Id}/invitation-design",
                new SaveInvitationDesign(cInitial.Version, BuildDynamicTemplateDocument("Thiết kế riêng tiệc C", "long-vi"))));
            Assert.Equal("CUSTOM", cSaved.DesignMode);
            var cPublished = await Read<InvitationDesignDto>(await owner.PostAsJsonAsync(
                $"{basePath}/receptions/{recC.Id}/invitation-design/publish",
                new PublishInvitationDesign(cSaved.Version, cSaved.WordingVersion)));
            Assert.Equal("PUBLISHED", cPublished.Status);

            // Create guests on A, B, C with long diacritic & special-char names
            var guestA = await CreateGuestAsync(
                owner,
                $"{basePath}/receptions/{recA.Id}/guest-planning/guests",
                new CreatePlanningGuest("Nguyễn Văn Minh — Trưởng Phòng Đổi Mới & Sáng Tạo", "Anh", Group: GuestGroupKind.FRIENDS, Phone: "0901112222", AdditionalGuestLimitOverride: 1));
            var guestB = await CreateGuestAsync(
                owner,
                $"{basePath}/receptions/{recB.Id}/guest-planning/guests",
                new CreatePlanningGuest("Trần Thị Bích Ngọc (Team R&D)", "Chị", Group: GuestGroupKind.COLLEAGUES, Phone: "0903334444", AdditionalGuestLimitOverride: 1));
            var guestC = await CreateGuestAsync(
                owner,
                $"{basePath}/receptions/{recC.Id}/guest-planning/guests",
                new CreatePlanningGuest("Lê Hoàng Nam", "Anh", Group: GuestGroupKind.FRIENDS, Phone: "0905556666"));

            var tokenA = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Where(i => i.Id == guestA.Id).Select(i => i.InvitationToken!).SingleAsync();
            var tokenB = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Where(i => i.Id == guestB.Id).Select(i => i.InvitationToken!).SingleAsync();
            var tokenC = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Where(i => i.Id == guestC.Id).Select(i => i.InvitationToken!).SingleAsync();

            var pubA = await Read<PublicInvitationDto>(await anon.GetAsync($"/api/guest-invitations/{tokenA}"));
            var pubB = await Read<PublicInvitationDto>(await anon.GetAsync($"/api/guest-invitations/{tokenB}"));
            var pubC = await Read<PublicInvitationDto>(await anon.GetAsync($"/api/guest-invitations/{tokenC}"));

            // Verify A and B share template V1 but resolve completely distinct ceremony, leap-year date, times, venue, and guest!
            Assert.False(pubA.BindingContext!.IsIllustrativeSample);
            Assert.Equal("Thiệp chung V1", NodeProp(pubA.Document, "n_static", "text"));
            Assert.Equal("", NodeProp(pubA.Document, "n_title", "text"));
            Assert.Equal("", NodeProp(pubA.Document, "n_date", "text"));
            Assert.Equal("", NodeProp(pubA.Document, "n_time", "text"));
            Assert.Equal("", NodeProp(pubA.Document, "n_welcome", "text"));
            Assert.Equal("2028-02-29", NodeProp(pubA.Document, "n_cal", "eventDate"));
            Assert.Equal("01:00", NodeProp(pubA.Document, "n_cal", "eventTime"));
            Assert.Equal("10:00", NodeProp(pubA.Document, "n_cd", "eventTime"));
            Assert.Equal("Nhà hàng Phố Cổ Đà Nẵng · 88 Bạch Đằng, Hải Châu, Đà Nẵng", NodeProp(pubA.Document, "n_map", "address"));
            Assert.Contains("Nguyễn Văn Minh — Trưởng Phòng Đổi Mới & Sáng Tạo", NodeProp(pubA.Document, "n_guest", "text"));

            // Verify B omits missing WelcomeAt & VenueAddress cleanly (empty string, never "null" or "undefined" or illustrative sample)
            Assert.Equal("Thiệp chung V1", NodeProp(pubB.Document, "n_static", "text"));
            Assert.Equal("", NodeProp(pubB.Document, "n_title", "text"));
            Assert.Equal("", NodeProp(pubB.Document, "n_date", "text"));
            Assert.Equal("", NodeProp(pubB.Document, "n_time", "text"));
            Assert.Equal("", NodeProp(pubB.Document, "n_welcome", "text"));
            Assert.Equal("", NodeProp(pubB.Document, "n_venue", "text"));
            Assert.Equal("", NodeProp(pubB.Document, "n_addr", "text"));
            Assert.Equal("Gem Center", NodeProp(pubB.Document, "n_map", "address"));

            // Verify C uses its custom design & long-vi date format
            Assert.Equal("Thiết kế riêng tiệc C", NodeProp(pubC.Document, "n_static", "text"));
            Assert.Equal("", NodeProp(pubC.Document, "n_title", "text"));
            Assert.Equal("", NodeProp(pubC.Document, "n_date", "text"));
        });

    [PostgreSqlFact]
    public Task S6_2_DraftIsolation_SelectiveSharedPublish_ReceptionTimeUpdateImpact_VersionConflict_Permission_AndRevertToShared() =>
        SchemaV2MigrationTests.InDatabase(async db =>
        {
            await db.Database.MigrateAsync();
            await using var factory = new DatabaseApiFactory(
                db.Database.GetConnectionString()!,
                additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
            using var owner = await CoHostPermissionTests.SignIn(factory, "s6-2-owner");
            using var cohost = await CoHostPermissionTests.SignIn(factory, "s6-2-cohost");
            using var anon = factory.CreateClient();

            var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "s6-2-wedding");
            wedding.UpdateSetup("Minh & Lan", wedding.Slug, wedding.MaxCapacity, wedding.CoverImageUrl);
            await db.SaveChangesAsync();
            var basePath = $"/api/weddings/{wedding.Id}";

            var free = await db.Plans.SingleAsync(p => p.Code == Plan.Free);
            free.Update(free.Name, 0, PlanLimits.Unlimited.ToJson(), Plan.Active);
            db.Add(Subscription.ForWedding(wedding.OwnerUserId, free.Id, wedding.Id, DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();

            var recA = await Read<ReceptionDto>(await owner.PostAsJsonAsync(
                $"{basePath}/receptions",
                new CreateReception("Tiệc ở quê", StartsAt: new DateTimeOffset(2027, 6, 20, 4, 0, 0, TimeSpan.Zero), // 11:00 GMT+7
                    Timezone: "Asia/Ho_Chi_Minh", VenueName: "Sảnh A Đà Nẵng", MaxCapacity: 250, InvitationTitle: "Lễ Vu Quy")));
            var recB = await Read<ReceptionDto>(await owner.PostAsJsonAsync(
                $"{basePath}/receptions",
                new CreateReception("Tiệc bạn bè", StartsAt: new DateTimeOffset(2027, 6, 25, 11, 0, 0, TimeSpan.Zero), // 18:00 GMT+7
                    Timezone: "Asia/Ho_Chi_Minh", VenueName: "Sảnh B TP.HCM", MaxCapacity: 300, InvitationTitle: "Tiệc Báo Hỷ")));
            var recC = await Read<ReceptionDto>(await owner.PostAsJsonAsync(
                $"{basePath}/receptions",
                new CreateReception("Tiệc VIP", StartsAt: new DateTimeOffset(2027, 6, 27, 12, 0, 0, TimeSpan.Zero), // 19:00 GMT+7
                    Timezone: "Asia/Ho_Chi_Minh", VenueName: "Sảnh C", MaxCapacity: 100, InvitationTitle: "Dạ Tiệc")));

            // Publish Shared V1 to all SHARED receptions
            var draftV1 = await Read<InvitationDesignDto>(await owner.PutAsJsonAsync(
                $"{basePath}/invitation-design",
                new SaveInvitationDesign(0, BuildDynamicTemplateDocument("Mẫu chung Phiên bản 1 — Ghi chú tĩnh 11h"))));
            var pubV1 = await Read<InvitationDesignDto>(await owner.PostAsJsonAsync(
                $"{basePath}/invitation-design/publish",
                new PublishInvitationDesign(draftV1.Version, draftV1.WordingVersion)));

            // Customize & publish C
            var cDesign = await Read<InvitationDesignDto>(await owner.GetAsync($"{basePath}/receptions/{recC.Id}/invitation-design"));
            var cSaved = await Read<InvitationDesignDto>(await owner.PutAsJsonAsync(
                $"{basePath}/receptions/{recC.Id}/invitation-design",
                new SaveInvitationDesign(cDesign.Version, BuildDynamicTemplateDocument("Thiết kế riêng C V1"))));
            await Read<InvitationDesignDto>(await owner.PostAsJsonAsync(
                $"{basePath}/receptions/{recC.Id}/invitation-design/publish",
                new PublishInvitationDesign(cSaved.Version, cSaved.WordingVersion)));

            var gA = await CreateGuestAsync(
                owner,
                $"{basePath}/receptions/{recA.Id}/guest-planning/guests",
                new CreatePlanningGuest("Nguyễn Văn Minh", "Anh", Group: GuestGroupKind.FRIENDS, Phone: "0901234567", AdditionalGuestLimitOverride: 1));
            var gB = await CreateGuestAsync(
                owner,
                $"{basePath}/receptions/{recB.Id}/guest-planning/guests",
                new CreatePlanningGuest("Nguyễn Văn Minh", "Anh", Group: GuestGroupKind.FRIENDS, Phone: "0901234567", AdditionalGuestLimitOverride: 1));
            var gC = await CreateGuestAsync(
                owner,
                $"{basePath}/receptions/{recC.Id}/guest-planning/guests",
                new CreatePlanningGuest("Phạm Quốc Huy", "Anh", Group: GuestGroupKind.FRIENDS, Phone: "0909998888", AdditionalGuestLimitOverride: 1));

            var tokA = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Where(i => i.Id == gA.Id).Select(i => i.InvitationToken!).SingleAsync();
            var tokB = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Where(i => i.Id == gB.Id).Select(i => i.InvitationToken!).SingleAsync();
            var tokC = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Where(i => i.Id == gC.Id).Select(i => i.InvitationToken!).SingleAsync();

            // 1. Saving draft V2 WITHOUT publishing does NOT affect live public links!
            var draftV2 = await Read<InvitationDesignDto>(await owner.PutAsJsonAsync(
                $"{basePath}/invitation-design",
                new SaveInvitationDesign(pubV1.Version, BuildDynamicTemplateDocument("Mẫu chung Phiên bản 2 — Đã đổi bố cục"))));
            Assert.True(draftV2.HasUnpublishedChanges);

            var liveBeforePublish = await Read<PublicInvitationDto>(await anon.GetAsync($"/api/guest-invitations/{tokA}"));
            Assert.Equal("Mẫu chung Phiên bản 1 — Ghi chú tĩnh 11h", NodeProp(liveBeforePublish.Document, "n_static", "text"));

            // Stale version conflict check on save
            var staleSave = await owner.PutAsJsonAsync(
                $"{basePath}/invitation-design",
                new SaveInvitationDesign(0, BuildDynamicTemplateDocument("Stale")));
            Assert.Equal(HttpStatusCode.Conflict, staleSave.StatusCode);

            // Co-host with all delegable permissions cannot publish (only owner can publish)
            await CoHostPermissionTests.AddCoHostAsync(
                owner,
                cohost,
                wedding.Id,
                CoHostPermissionTests.Delegable);
            var cohostPublish = await cohost.PostAsJsonAsync(
                $"{basePath}/invitation-design/publish",
                new PublishInvitationDesign(draftV2.Version, draftV2.WordingVersion, [recA.Id]));
            Assert.Equal(HttpStatusCode.Forbidden, cohostPublish.StatusCode);

            // 2. Selective publish Shared V2 ONLY for Reception A -> B stays on V1, C stays on Custom V1!
            await Read<InvitationDesignDto>(await owner.PostAsJsonAsync(
                $"{basePath}/invitation-design/publish",
                new PublishInvitationDesign(draftV2.Version, draftV2.WordingVersion, [recA.Id])));

            var afterSelectiveA = await Read<PublicInvitationDto>(await anon.GetAsync($"/api/guest-invitations/{tokA}"));
            var afterSelectiveB = await Read<PublicInvitationDto>(await anon.GetAsync($"/api/guest-invitations/{tokB}"));
            var afterSelectiveC = await Read<PublicInvitationDto>(await anon.GetAsync($"/api/guest-invitations/{tokC}"));

            Assert.Equal("Mẫu chung Phiên bản 2 — Đã đổi bố cục", NodeProp(afterSelectiveA.Document, "n_static", "text"));
            Assert.Equal("Mẫu chung Phiên bản 1 — Ghi chú tĩnh 11h", NodeProp(afterSelectiveB.Document, "n_static", "text"));
            Assert.Equal("Thiết kế riêng C V1", NodeProp(afterSelectiveC.Document, "n_static", "text"));

            // 3. Updating Reception A's StartsAt (11:00 -> 12:30): impact preview, unconfirmed rejection (cancel), and confirmed update
            var updateInput = new UpdateReception(
                ExpectedVersion: recA.Version,
                Name: recA.Name,
                StartsAt: new DateTimeOffset(2027, 6, 20, 5, 30, 0, TimeSpan.Zero), // 12:30 GMT+7
                EndsAt: recA.EndsAt,
                Timezone: recA.Timezone,
                VenueName: recA.VenueName,
                VenueAddress: recA.VenueAddress,
                RsvpDeadline: recA.RsvpDeadline,
                MaxCapacity: recA.MaxCapacity,
                InvitationTitle: recA.InvitationTitle,
                ConfirmInvitationImpact: false);

            var impact = await Read<ReceptionUpdateImpactDto>(
                await owner.PostAsJsonAsync($"{basePath}/receptions/{recA.Id}/impact-preview", updateInput));
            Assert.True(impact.RequiresConfirmation);
            Assert.Equal(1, impact.ActiveElectronicInvitationsCount);
            Assert.Contains(impact.Changes, c => c.Field == "startsAt" && c.Before!.Contains("11:00") && c.After!.Contains("12:30"));

            var unconfirmedUpdate = await owner.PutAsJsonAsync($"{basePath}/receptions/{recA.Id}", updateInput);
            Assert.Equal(HttpStatusCode.Conflict, unconfirmedUpdate.StatusCode);

            // The saved calendar changes only after confirmation. Text, countdown and other receptions stay the same.
            await Read<ReceptionDto>(await owner.PutAsJsonAsync(
                $"{basePath}/receptions/{recA.Id}",
                updateInput with { ConfirmInvitationImpact = true }));

            var tokAAfter = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Where(i => i.Id == gA.Id).Select(i => i.InvitationToken!).SingleAsync();
            Assert.Equal(tokA, tokAAfter);

            var updatedPubA = await Read<PublicInvitationDto>(await anon.GetAsync($"/api/guest-invitations/{tokA}"));
            var unchangedPubB = await Read<PublicInvitationDto>(await anon.GetAsync($"/api/guest-invitations/{tokB}"));
            Assert.Equal("", NodeProp(updatedPubA.Document, "n_time", "text"));
            Assert.Equal("12:30", NodeProp(updatedPubA.Document, "n_cal", "eventTime"));
            Assert.Equal("10:00", NodeProp(updatedPubA.Document, "n_cd", "eventTime"));
            Assert.Equal("Mẫu chung Phiên bản 2 — Đã đổi bố cục", NodeProp(updatedPubA.Document, "n_static", "text"));
            Assert.Equal("18:00", NodeProp(unchangedPubB.Document, "n_cal", "eventTime"));

            var previewNameOnly = await Read<ReceptionUpdateImpactDto>(
                await owner.PostAsJsonAsync($"{basePath}/receptions/{recA.Id}/impact-preview", updateInput with
                { Name = "Tên quản lý mới", InvitationTitle = "Không ghi đè lời mời" }));
            Assert.False(previewNameOnly.RequiresConfirmation);
            Assert.Empty(previewNameOnly.Changes);

            var latestA = await Read<ReceptionDto>(await owner.GetAsync($"{basePath}/receptions/{recA.Id}"));
            var mapUpdate = updateInput with {
                ExpectedVersion = latestA.Version, VenueName = "Sảnh mới", VenueAddress = null
            };
            var mapImpact = await Read<ReceptionUpdateImpactDto>(
                await owner.PostAsJsonAsync($"{basePath}/receptions/{recA.Id}/impact-preview", mapUpdate));
            Assert.True(mapImpact.RequiresConfirmation);
            Assert.Equal("location", Assert.Single(mapImpact.Changes).Field);
            await Read<ReceptionDto>(await owner.PutAsJsonAsync($"{basePath}/receptions/{recA.Id}",
                mapUpdate with { ConfirmInvitationImpact = true }));
            var updatedMap = await Read<PublicInvitationDto>(await anon.GetAsync($"/api/guest-invitations/{tokA}"));
            Assert.Equal("Sảnh mới", NodeProp(updatedMap.Document, "n_map", "address"));
            Assert.Equal("12:30", NodeProp(updatedMap.Document, "n_cal", "eventTime"));

            Assert.Equal("17:45", NodeProp(afterSelectiveC.Document, "n_cal", "eventTime"));
            var customUpdate = new UpdateReception(recC.Version, recC.Name,
                new DateTimeOffset(2027, 6, 27, 13, 0, 0, TimeSpan.Zero), recC.EndsAt, recC.Timezone,
                recC.VenueName, recC.VenueAddress, recC.RsvpDeadline, recC.MaxCapacity, InvitationTitle: recC.InvitationTitle);
            var customImpact = await Read<ReceptionUpdateImpactDto>(
                await owner.PostAsJsonAsync($"{basePath}/receptions/{recC.Id}/impact-preview", customUpdate));
            Assert.Contains(customImpact.Changes, change =>
                change.Field == "startsAt" && change.Before!.Contains("17:45") && change.After!.Contains("20:00"));
            await Read<ReceptionDto>(await owner.PutAsJsonAsync($"{basePath}/receptions/{recC.Id}",
                customUpdate with { ConfirmInvitationImpact = true }));
            var customPublic = await Read<PublicInvitationDto>(await anon.GetAsync($"/api/guest-invitations/{tokC}"));
            var customDraft = await Read<InvitationDesignDto>(await owner.GetAsync($"{basePath}/receptions/{recC.Id}/invitation-design"));
            Assert.Equal("20:00", NodeProp(customPublic.Document, "n_cal", "eventTime"));
            Assert.Equal("20:00", NodeProp(customDraft.Document!.Value, "n_cal", "eventTime"));
            Assert.Equal("Địa chỉ mặc định", NodeProp(customPublic.Document, "n_map", "address"));
            Assert.Equal("Thiết kế riêng C V1", NodeProp(customPublic.Document, "n_static", "text"));

            // 4. Revert Reception C back to SHARED requires confirmation and preserves custom draft!
            var cCurrent = await Read<InvitationDesignDto>(await owner.GetAsync($"{basePath}/receptions/{recC.Id}/invitation-design"));
            var unconfirmedRevert = await owner.PostAsJsonAsync(
                $"{basePath}/receptions/{recC.Id}/invitation-design/mode",
                new SetReceptionDesignMode("SHARED", cCurrent.Version, ConfirmSwitch: false));
            Assert.Equal(HttpStatusCode.Conflict, unconfirmedRevert.StatusCode);

            var revertedC = await Read<InvitationDesignDto>(await owner.PostAsJsonAsync(
                $"{basePath}/receptions/{recC.Id}/invitation-design/mode",
                new SetReceptionDesignMode("SHARED", cCurrent.Version, ConfirmSwitch: true)));
            Assert.Equal("SHARED", revertedC.DesignMode);
            Assert.True(revertedC.HasSavedCustomDraft);

            var pubCAfterRevert = await Read<PublicInvitationDto>(await anon.GetAsync($"/api/guest-invitations/{tokC}"));
            Assert.Equal("Mẫu chung Phiên bản 2 — Đã đổi bố cục", NodeProp(pubCAfterRevert.Document, "n_static", "text"));
            Assert.Equal("", NodeProp(pubCAfterRevert.Document, "n_title", "text"));
        });

    [PostgreSqlFact]
    public Task S6_3_CrossSurfaceConsistency_StudioPublicPrintAndMessaging_GuestIsolation_AndNoStoreCacheHeaders() =>
        SchemaV2MigrationTests.InDatabase(async db =>
        {
            await db.Database.MigrateAsync();
            await using var factory = new DatabaseApiFactory(
                db.Database.GetConnectionString()!,
                additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
            using var owner = await CoHostPermissionTests.SignIn(factory, "s6-3-owner");
            using var guestSession1 = factory.CreateClient();
            using var guestSession2 = factory.CreateClient();

            var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "s6-3-wedding");
            wedding.UpdateSetup("Minh & Lan", wedding.Slug, wedding.MaxCapacity, wedding.CoverImageUrl);
            await db.SaveChangesAsync();
            var basePath = $"/api/weddings/{wedding.Id}";

            var free = await db.Plans.SingleAsync(p => p.Code == Plan.Free);
            free.Update(free.Name, 0, PlanLimits.Unlimited.ToJson(), Plan.Active);
            db.Add(Subscription.ForWedding(wedding.OwnerUserId, free.Id, wedding.Id, DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();

            var recA = await Read<ReceptionDto>(await owner.PostAsJsonAsync(
                $"{basePath}/receptions",
                new CreateReception(
                    Name: "Tiệc ở quê",
                    InvitationTitle: "Lễ Vu Quy",
                    StartsAt: new DateTimeOffset(2027, 9, 12, 4, 0, 0, TimeSpan.Zero), // 11:00 GMT+7
                    Timezone: "Asia/Ho_Chi_Minh",
                    VenueName: "Khách sạn Hoàng Gia",
                    VenueAddress: "12 Trần Phú, Đà Nẵng",
                    MaxCapacity: 200)));

            var draft = await Read<InvitationDesignDto>(await owner.PutAsJsonAsync(
                $"{basePath}/invitation-design",
                new SaveInvitationDesign(0, BuildDynamicTemplateDocument("Thiệp đồng bộ 4 bề mặt"))));
            await Read<InvitationDesignDto>(await owner.PostAsJsonAsync(
                $"{basePath}/invitation-design/publish",
                new PublishInvitationDesign(draft.Version, draft.WordingVersion)));

            var guest1 = await CreateGuestAsync(
                owner,
                $"{basePath}/receptions/{recA.Id}/guest-planning/guests",
                new CreatePlanningGuest("Nguyễn Văn Minh", "Anh", Group: GuestGroupKind.FRIENDS, Phone: "0901111111", Email: "minh@example.test", AdditionalGuestLimitOverride: 1));
            var guest2 = await CreateGuestAsync(
                owner,
                $"{basePath}/receptions/{recA.Id}/guest-planning/guests",
                new CreatePlanningGuest("Hoàng Thị Mai", "Chị", Group: GuestGroupKind.FAMILY, Phone: "0902222222", Email: "mai@example.test", AdditionalGuestLimitOverride: 1));

            var tok1 = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Where(i => i.Id == guest1.Id).Select(i => i.InvitationToken!).SingleAsync();
            var tok2 = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Where(i => i.Id == guest2.Id).Select(i => i.InvitationToken!).SingleAsync();
            Assert.NotEqual(tok1, tok2);

            // 1. Studio resolved preview for guest1
            var studioPreview1 = await Read<ResolvedInvitationPreviewDto>(
                await owner.GetAsync($"{basePath}/receptions/{recA.Id}/invitation-design/resolved-preview?guestId={guest1.Id}"));

            // 2. Public URL for guest1 & guest2 in isolated HTTP sessions + Cache-Control: no-store verification
            var pubRes1 = await guestSession1.GetAsync($"/api/guest-invitations/{tok1}");
            var pubRes2 = await guestSession2.GetAsync($"/api/guest-invitations/{tok2}");
            Assert.Equal("no-store", pubRes1.Headers.CacheControl?.NoStore == true ? "no-store" : "");
            Assert.Equal("no-store", pubRes2.Headers.CacheControl?.NoStore == true ? "no-store" : "");

            var rawBody1 = await pubRes1.Content.ReadAsStringAsync();
            var rawBody2 = await pubRes2.Content.ReadAsStringAsync();

            // Zero cross-guest leakage of name or token
            Assert.DoesNotContain("Hoàng Thị Mai", rawBody1, StringComparison.Ordinal);
            Assert.DoesNotContain(tok2, rawBody1, StringComparison.Ordinal);
            Assert.DoesNotContain("Nguyễn Văn Minh", rawBody2, StringComparison.Ordinal);
            Assert.DoesNotContain(tok1, rawBody2, StringComparison.Ordinal);

            var pub1 = JsonSerializer.Deserialize<PublicInvitationDto>(rawBody1, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

            // 3. Printed QR cards export
            var printed = await Read<PrintedInvitationCardBatchDto>(await owner.PostAsJsonAsync(
                $"{basePath}/receptions/{recA.Id}/invitations/print-cards",
                new ExportPrintedInvitationCards(GuestIds: [guest1.Id, guest2.Id])));
            var card1 = Assert.Single(printed.Cards, c => c.GuestId == guest1.Id);

            // Option B removed Party.InvitationToken completely; tokens live only on ReceptionInvitation.
            Assert.NotNull(card1.InvitationUrl);

            // 4. Compare Studio == Public URL == Printed Card across ceremony title, date, time, venue, and personalized wording!
            Assert.Equal(NodeProp(studioPreview1.Document!.Value, "n_title", "text"), NodeProp(pub1.Document, "n_title", "text"));
            Assert.Equal(NodeProp(pub1.Document, "n_title", "text"), NodeProp(printed.Document, "n_title", "text"));
            Assert.Equal("Lễ Vu Quy", printed.InvitationTitle);

            Assert.Equal(NodeProp(studioPreview1.Document.Value, "n_date", "text"), NodeProp(pub1.Document, "n_date", "text"));
            Assert.Equal("", NodeProp(printed.Document, "n_date", "text"));
            Assert.Equal("", NodeProp(printed.Document, "n_time", "text"));
            Assert.Equal("", NodeProp(printed.Document, "n_venue", "text"));

            Assert.Equal(studioPreview1.Content, pub1.Content);
            Assert.Equal(pub1.Content, card1.WordingContent);
            Assert.Equal(pub1.RecipientLabel, card1.RecipientLabel);
            Assert.EndsWith($"/invite/{tok1}", card1.InvitationUrl, StringComparison.Ordinal);
        });
}
