using InviteMe.Application.Features.Invitations;

namespace InviteMe.Api.Endpoints;

internal static class InvitationDesignEndpoints
{
    public static IEndpointRouteBuilder MapInvitationDesign(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/weddings/{weddingId:guid}/invitation-design-overview",
            (Guid weddingId, InvitationDesignHandler handler, CancellationToken ct) => handler.GetOverviewAsync(weddingId, ct))
            .RequireAuthorization().WithTags("InvitationDesignEndpoints");

        var weddingGroup = endpoints.MapGroup("/api/weddings/{weddingId:guid}/invitation-design")
            .RequireAuthorization().WithTags("InvitationDesignEndpoints");
        MapRoutes(weddingGroup);
        weddingGroup.MapGet("/resolved-preview",
            (Guid weddingId, Guid? receptionId, Guid? guestId, InvitationDesignHandler handler, CancellationToken ct) =>
                handler.GetResolvedPreviewAsync(weddingId, receptionId, guestId, ct));

        var receptionGroup = endpoints.MapGroup("/api/weddings/{weddingId:guid}/receptions/{receptionId:guid}/invitation-design")
            .RequireAuthorization().AddEndpointFilter<ReceptionScopeFilter>().WithTags("Reception invitation-design");
        MapRoutes(receptionGroup);
        receptionGroup.MapPost("/mode",
            (Guid weddingId, SetReceptionDesignMode input, InvitationDesignHandler handler, CancellationToken ct) =>
                handler.SetModeAsync(weddingId, input, ct));
        receptionGroup.MapGet("/resolved-preview",
            (Guid weddingId, Guid receptionId, Guid? guestId, InvitationDesignHandler handler, CancellationToken ct) =>
                handler.GetResolvedPreviewAsync(weddingId, receptionId, guestId, ct));

        endpoints.MapPost("/api/weddings/{weddingId:guid}/receptions/{receptionId:guid}/invitation-design/copy",
            (Guid weddingId, CopyReceptionInvitation input, InvitationDesignHandler handler, CancellationToken ct) => handler.CopyAsync(weddingId, input, ct))
            .RequireAuthorization().AddEndpointFilter<ReceptionScopeFilter>().WithTags("Reception invitation-design");

        endpoints.MapGet("/api/guest-invitations/{token}", async (string token, [Microsoft.AspNetCore.Mvc.FromQuery(Name = "for")] string? forGuest, InvitationDesignHandler handler, HttpContext http, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            http.Response.Headers["Referrer-Policy"] = "no-referrer";
            // It only decides whose name comes first: a link cut off by a mail app must still open the invitation.
            return await handler.PublicAsync(token, ct, Guid.TryParse(forGuest, out var forGuestId) ? forGuestId : null);
        }).AllowAnonymous().RequireRateLimiting("guest-invitation").WithTags("Guest Invitation");

        return endpoints;
    }

    private static void MapRoutes(RouteGroupBuilder group)
    {
        group.MapGet("", (Guid weddingId, InvitationDesignHandler handler, CancellationToken ct) => handler.GetAsync(weddingId, ct));
        group.MapPut("", (Guid weddingId, SaveInvitationDesign input, InvitationDesignHandler handler, CancellationToken ct) => handler.SaveAsync(weddingId, input, ct));
        group.MapPost("/publish", (Guid weddingId, PublishInvitationDesign input, InvitationDesignHandler handler, CancellationToken ct) => handler.PublishAsync(weddingId, input, ct));
        group.MapPost("/unpublish", (Guid weddingId, UnpublishInvitationDesign input, InvitationDesignHandler handler, CancellationToken ct) => handler.UnpublishAsync(weddingId, input, ct));
    }
}
