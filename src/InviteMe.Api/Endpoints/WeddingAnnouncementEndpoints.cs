using InviteMe.Application.Features.Weddings.Announcements;
using InviteMe.Application.Features.Weddings.Website;

namespace InviteMe.Api.Endpoints;

internal static class WeddingAnnouncementEndpoints
{
    public static IEndpointRouteBuilder MapWeddingAnnouncements(this IEndpointRouteBuilder endpoints)
    {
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
}
