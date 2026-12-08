using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Ports.Authentication;

namespace InviteMe.Api.Endpoints;

internal static class DemoRsvpEndpoints
{
    public static IEndpointRouteBuilder MapDemoRsvp(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/weddings/{weddingId:guid}/receptions/{receptionId:guid}/demo-rsvp")
            .RequireAuthorization().WithTags("Demo RSVP").AddEndpointFilter<ReceptionScopeFilter>();
        group.MapPost("", async (Guid weddingId, Guid receptionId, StartDemoRsvp input, IDemoRsvpRunner job,
            ICurrentUser user, CancellationToken ct) =>
        {
            var status = await job.StartAsOwnerAsync(weddingId, receptionId, user.UserId, input, ct);
            return Results.Accepted($"/api/weddings/{weddingId}/receptions/{receptionId}/demo-rsvp", status);
        }).WithName("StartDemoRsvpJob").Produces<DemoRsvpProgress>(202).ProducesProblem(403).ProducesProblem(409);
        group.MapGet("", (Guid weddingId, Guid receptionId, IDemoRsvpRunner job,
            ICurrentUser user, CancellationToken ct) =>
            job.GetAsOwnerAsync(weddingId, receptionId, user.UserId, ct))
            .WithName("GetDemoRsvpJob").Produces<DemoRsvpProgress>().ProducesProblem(403);
        group.MapDelete("", (Guid weddingId, Guid receptionId, IDemoRsvpRunner job,
            ICurrentUser user, CancellationToken ct) =>
            job.ResetAsOwnerAsync(weddingId, receptionId, user.UserId, ct))
            .WithName("ResetDemoRsvpData").Produces<DemoRsvpProgress>().ProducesProblem(403).ProducesProblem(409);
        return endpoints;
    }
}
