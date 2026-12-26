using InviteMe.Api.Authorization;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Weddings.Announcements;
using InviteMe.Application.Features.Weddings.Website;
using InviteMe.Application.Ports.Authentication;

namespace InviteMe.Api.Endpoints;

internal static class WeddingAnnouncementEndpoints
{
    public static IEndpointRouteBuilder MapWeddingAnnouncements(this IEndpointRouteBuilder endpoints)
    {
        // Public catalog of published announcement templates
        endpoints.MapGet("/api/announcement-templates", (AnnouncementTemplateHandler handler, CancellationToken ct) =>
                handler.ListPublicAsync(ct))
            .AllowAnonymous()
            .WithTags("Wedding Announcement Templates")
            .WithName("ListPublicAnnouncementTemplates")
            .Produces<IReadOnlyList<AnnouncementTemplateDto>>();

        // Platform Admin management of announcement templates
        var adminTemplates = endpoints.MapGroup("/api/admin/announcement-templates")
            .RequireAuthorization("PlatformAdmin")
            .WithTags("Wedding Announcement Templates (Admin)");

        adminTemplates.MapGet("", (AnnouncementTemplateHandler handler, CancellationToken ct) =>
                handler.ListAdminAsync(ct))
            .RequireAuthorization(AdminPolicyNames.TemplatesView)
            .WithName("ListAdminAnnouncementTemplates")
            .Produces<IReadOnlyList<AdminAnnouncementTemplateDto>>();

        adminTemplates.MapGet("/{id:guid}", (Guid id, AnnouncementTemplateHandler handler, CancellationToken ct) =>
                handler.GetAdminAsync(id, ct))
            .RequireAuthorization(AdminPolicyNames.TemplatesView)
            .WithName("GetAdminAnnouncementTemplate")
            .Produces<AdminAnnouncementTemplateDto>()
            .ProducesProblem(404);

        adminTemplates.MapPost("", async (CreateAnnouncementTemplateInput input, AnnouncementTemplateHandler handler,
                ICurrentUser current, CancellationToken ct) =>
            Results.Json(await handler.CreateAsync(input, RequireActor(current), ct), statusCode: StatusCodes.Status201Created))
            .RequireAuthorization(AdminPolicyNames.TemplatesManage)
            .WithName("CreateAdminAnnouncementTemplate")
            .Produces<AdminAnnouncementTemplateDto>(StatusCodes.Status201Created)
            .ProducesProblem(400).ProducesProblem(409);

        adminTemplates.MapPut("/{id:guid}", (Guid id, UpdateAnnouncementTemplateInput input, AnnouncementTemplateHandler handler,
                ICurrentUser current, CancellationToken ct) =>
                handler.UpdateAsync(id, input, RequireActor(current), ct))
            .RequireAuthorization(AdminPolicyNames.TemplatesManage)
            .WithName("UpdateAdminAnnouncementTemplate")
            .Produces<AdminAnnouncementTemplateDto>()
            .ProducesProblem(400).ProducesProblem(404).ProducesProblem(409);

        adminTemplates.MapPost("/{id:guid}/publish", (Guid id, AnnouncementTemplateVersionInput input, AnnouncementTemplateHandler handler,
                ICurrentUser current, CancellationToken ct) =>
                handler.PublishAsync(id, input.ExpectedVersion, RequireActor(current), ct))
            .RequireAuthorization(AdminPolicyNames.TemplatesManage)
            .WithName("PublishAdminAnnouncementTemplate")
            .Produces<AdminAnnouncementTemplateDto>()
            .ProducesProblem(404).ProducesProblem(409);

        adminTemplates.MapPost("/{id:guid}/archive", (Guid id, AnnouncementTemplateVersionInput input, AnnouncementTemplateHandler handler,
                ICurrentUser current, CancellationToken ct) =>
                handler.ArchiveAsync(id, input.ExpectedVersion, true, RequireActor(current), ct))
            .RequireAuthorization(AdminPolicyNames.TemplatesManage)
            .WithName("ArchiveAdminAnnouncementTemplate")
            .Produces<AdminAnnouncementTemplateDto>()
            .ProducesProblem(404).ProducesProblem(409);

        adminTemplates.MapPost("/{id:guid}/unarchive", (Guid id, AnnouncementTemplateVersionInput input, AnnouncementTemplateHandler handler,
                ICurrentUser current, CancellationToken ct) =>
                handler.ArchiveAsync(id, input.ExpectedVersion, false, RequireActor(current), ct))
            .RequireAuthorization(AdminPolicyNames.TemplatesManage)
            .WithName("UnarchiveAdminAnnouncementTemplate")
            .Produces<AdminAnnouncementTemplateDto>()
            .ProducesProblem(404).ProducesProblem(409);

        adminTemplates.MapDelete("/{id:guid}", async (Guid id, int expectedVersion, AnnouncementTemplateHandler handler,
                ICurrentUser current, CancellationToken ct) =>
        {
            await handler.DeleteAsync(id, expectedVersion, RequireActor(current), ct);
            return Results.NoContent();
        })
            .RequireAuthorization(AdminPolicyNames.TemplatesManage)
            .WithName("DeleteAdminAnnouncementTemplate")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(404).ProducesProblem(409);

        // Platform Admin force-unpublish & moderation lock/unlock for policy violations on a wedding announcement
        endpoints.MapPost("/api/admin/weddings/{weddingId:guid}/announcement/unpublish",
                (Guid weddingId, AdminForceUnpublishAnnouncementInput input, WeddingAnnouncementHandler handler,
                    ICurrentUser current, CancellationToken ct) =>
                    handler.AdminForceUnpublishAsync(weddingId, RequireActor(current), input.Reason, ct))
            .RequireAuthorization("PlatformAdmin")
            .RequireAuthorization(AdminPolicyNames.WeddingsManage)
            .WithTags("Platform Administration")
            .WithName("AdminForceUnpublishWeddingAnnouncement")
            .Produces<AnnouncementDto>()
            .ProducesProblem(400).ProducesProblem(403).ProducesProblem(404).ProducesProblem(409);

        endpoints.MapPost("/api/admin/weddings/{weddingId:guid}/announcement/unlock",
                (Guid weddingId, WeddingAnnouncementHandler handler, ICurrentUser current, CancellationToken ct) =>
                    handler.AdminUnlockAsync(weddingId, RequireActor(current), ct))
            .RequireAuthorization("PlatformAdmin")
            .RequireAuthorization(AdminPolicyNames.WeddingsManage)
            .WithTags("Platform Administration")
            .WithName("AdminUnlockWeddingAnnouncement")
            .Produces<AnnouncementDto>()
            .ProducesProblem(403).ProducesProblem(404).ProducesProblem(409);

        // Host wedding announcement endpoints
        var host = endpoints.MapGroup("/api/weddings/{weddingId:guid}/announcement")
            .RequireAuthorization()
            .WithTags("Wedding Announcement");

        host.MapGet("", (Guid weddingId, WeddingAnnouncementHandler handler, CancellationToken ct) =>
                handler.GetAsync(weddingId, ct))
            .WithName("GetWeddingAnnouncement")
            .Produces<AnnouncementDto>()
            .ProducesProblem(403).ProducesProblem(404);

        host.MapPut("", (Guid weddingId, SaveAnnouncementInput input, WeddingAnnouncementHandler handler, CancellationToken ct) =>
                handler.SaveAsync(weddingId, input, ct))
            .WithName("SaveWeddingAnnouncement")
            .Produces<AnnouncementDto>()
            .ProducesProblem(400).ProducesProblem(403).ProducesProblem(404).ProducesProblem(409);

        host.MapPost("/publish", (Guid weddingId, AnnouncementVersionInput input, WeddingAnnouncementHandler handler, CancellationToken ct) =>
                handler.PublishAsync(weddingId, input.ExpectedVersion, ct))
            .WithName("PublishWeddingAnnouncement")
            .Produces<AnnouncementDto>()
            .ProducesProblem(400).ProducesProblem(403).ProducesProblem(404).ProducesProblem(409);

        host.MapPost("/unpublish", (Guid weddingId, AnnouncementVersionInput input, WeddingAnnouncementHandler handler, CancellationToken ct) =>
                handler.UnpublishAsync(weddingId, input.ExpectedVersion, ct))
            .WithName("UnpublishWeddingAnnouncement")
            .Produces<AnnouncementDto>()
            .ProducesProblem(400).ProducesProblem(403).ProducesProblem(404).ProducesProblem(409);

        host.MapPost("/ai-copy", (Guid weddingId, GenerateAnnouncementCopyInput input, WeddingAnnouncementHandler handler, CancellationToken ct) =>
                handler.GenerateCopyAsync(weddingId, input, ct))
            .WithName("GenerateWeddingAnnouncementCopy")
            .RequireRateLimiting("AiInvitationGeneration")
            .Produces<GeneratedAnnouncementCopyDto>()
            .ProducesProblem(400).ProducesProblem(403).ProducesProblem(404).ProducesProblem(429);

        var pub = endpoints.MapGroup("/api/public/weddings/{slug}/announcement")
            .AllowAnonymous()
            .RequireRateLimiting("guest-invitation")
            .WithTags("Wedding Announcement (Public)");

        pub.MapGet("", (string slug, WeddingAnnouncementHandler handler, CancellationToken ct) =>
                handler.GetPublicAsync(slug, ct))
            .WithName("GetPublicWeddingAnnouncement")
            .Produces<PublicAnnouncementDto>()
            .ProducesProblem(404).ProducesProblem(410);

        pub.MapGet("/wishes", (string slug, HttpRequest request, WeddingAnnouncementHandler handler, CancellationToken ct) =>
                handler.ListPublicWishesAsync(slug, request.Headers["X-InviteMe-Visitor"].FirstOrDefault(), ct))
            .WithName("ListPublicAnnouncementWishes")
            .Produces<IReadOnlyList<StoryWishDto>>()
            .ProducesProblem(403).ProducesProblem(404).ProducesProblem(410);

        pub.MapPost("/wishes", (string slug, SubmitStoryWish input, WeddingAnnouncementHandler handler, CancellationToken ct) =>
                handler.AddPublicWishAsync(slug, input, ct))
            .WithName("AddPublicAnnouncementWish")
            .Produces<StoryWishDto>()
            .ProducesProblem(400).ProducesProblem(403).ProducesProblem(404).ProducesProblem(410);

        return endpoints;
    }

    private static Guid RequireActor(ICurrentUser current) => current.UserId is { } id && id != Guid.Empty
        ? id : throw new ApplicationProblemException(ProblemKind.Unauthenticated, "AUTHENTICATION_REQUIRED", "Vui lòng đăng nhập.");
}
