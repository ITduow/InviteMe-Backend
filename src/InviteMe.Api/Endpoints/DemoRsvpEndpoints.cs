using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Ports.Authentication;

namespace InviteMe.Api.Endpoints;

internal static class DemoRsvpEndpoints
{
    public static IEndpointRouteBuilder MapDemoRsvp(this IEndpointRouteBuilder endpoints)
    {
        var rsvpGroup = endpoints.MapGroup("/api/weddings/{weddingId:guid}/receptions/{receptionId:guid}/demo-rsvp")
            .RequireAuthorization().WithTags("Demo RSVP").AddEndpointFilter<ReceptionScopeFilter>();
        rsvpGroup.MapPost("", async (Guid weddingId, Guid receptionId, StartDemoRsvp input, IDemoRsvpRunner job,
            ICurrentUser user, CancellationToken ct) =>
        {
            var status = await job.StartAsOwnerAsync(weddingId, receptionId, user.UserId, input, ct);
            return Results.Accepted($"/api/weddings/{weddingId}/receptions/{receptionId}/demo-rsvp", status);
        }).WithName("StartDemoRsvpJob").Produces<DemoRsvpProgress>(202).ProducesProblem(400).ProducesProblem(403).ProducesProblem(409);
        rsvpGroup.MapGet("", (Guid weddingId, Guid receptionId, IDemoRsvpRunner job,
            ICurrentUser user, CancellationToken ct) =>
            job.GetAsOwnerAsync(weddingId, receptionId, user.UserId, ct))
            .WithName("GetDemoRsvpJob").Produces<DemoRsvpProgress>().ProducesProblem(403);
        rsvpGroup.MapDelete("", (Guid weddingId, Guid receptionId, IDemoRsvpRunner job,
            ICurrentUser user, CancellationToken ct) =>
            job.ResetAsOwnerAsync(weddingId, receptionId, user.UserId, ct))
            .WithName("ResetDemoRsvpData").Produces<DemoRsvpProgress>().ProducesProblem(403).ProducesProblem(409);

        var giftsGroup = endpoints.MapGroup("/api/weddings/{weddingId:guid}/receptions/{receptionId:guid}/demo-gifts")
            .RequireAuthorization().WithTags("Demo Gifts").AddEndpointFilter<ReceptionScopeFilter>();
        giftsGroup.MapPost("", async (Guid weddingId, Guid receptionId, StartDemoGifts input, IDemoGiftRunner job,
            ICurrentUser user, CancellationToken ct) =>
        {
            var status = await job.StartAsOwnerAsync(weddingId, receptionId, user.UserId, input, ct);
            return Results.Accepted($"/api/weddings/{weddingId}/receptions/{receptionId}/demo-gifts", status);
        }).WithName("StartDemoGiftsJob").Produces<DemoGiftProgress>(202).ProducesProblem(400).ProducesProblem(403).ProducesProblem(409);
        giftsGroup.MapGet("", (Guid weddingId, Guid receptionId, IDemoGiftRunner job,
            ICurrentUser user, CancellationToken ct) =>
            job.GetAsOwnerAsync(weddingId, receptionId, user.UserId, ct))
            .WithName("GetDemoGiftsJob").Produces<DemoGiftProgress>().ProducesProblem(403);
        giftsGroup.MapDelete("", (Guid weddingId, Guid receptionId, IDemoGiftRunner job,
            ICurrentUser user, CancellationToken ct) =>
            job.ResetAsOwnerAsync(weddingId, receptionId, user.UserId, ct))
            .WithName("ResetDemoGiftsData").Produces<DemoGiftProgress>().ProducesProblem(403).ProducesProblem(409);

        var checkInGroup = endpoints.MapGroup("/api/weddings/{weddingId:guid}/receptions/{receptionId:guid}/demo-check-in")
            .RequireAuthorization().WithTags("Demo Check-In").AddEndpointFilter<ReceptionScopeFilter>();
        checkInGroup.MapPost("", async (Guid weddingId, Guid receptionId, StartDemoCheckIn input, IDemoCheckInRunner job,
            ICurrentUser user, CancellationToken ct) =>
        {
            var status = await job.StartAsOwnerAsync(weddingId, receptionId, user.UserId, input, ct);
            return Results.Accepted($"/api/weddings/{weddingId}/receptions/{receptionId}/demo-check-in", status);
        }).WithName("StartDemoCheckInJob").Produces<DemoCheckInProgress>(202).ProducesProblem(400).ProducesProblem(403).ProducesProblem(409);
        checkInGroup.MapGet("", (Guid weddingId, Guid receptionId, IDemoCheckInRunner job,
            ICurrentUser user, CancellationToken ct) =>
            job.GetAsOwnerAsync(weddingId, receptionId, user.UserId, ct))
            .WithName("GetDemoCheckInJob").Produces<DemoCheckInProgress>().ProducesProblem(403);
        checkInGroup.MapDelete("", (Guid weddingId, Guid receptionId, IDemoCheckInRunner job,
            ICurrentUser user, CancellationToken ct) =>
            job.ResetAsOwnerAsync(weddingId, receptionId, user.UserId, ct))
            .WithName("ResetDemoCheckInData").Produces<DemoCheckInProgress>().ProducesProblem(403).ProducesProblem(409);

        return endpoints;
    }
}
