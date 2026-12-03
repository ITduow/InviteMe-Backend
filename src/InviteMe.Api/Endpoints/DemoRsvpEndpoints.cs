using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Application.Ports.Authentication;
using InviteMe.Infrastructure.Persistence;
using InviteMe.Infrastructure.Rsvps;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.Api.Endpoints;

internal static class DemoRsvpEndpoints
{
    public static IEndpointRouteBuilder MapDemoRsvp(this IEndpointRouteBuilder endpoints, IConfiguration configuration)
    {
        if (!configuration.GetValue<bool>("DemoRsvp:Enabled")) return endpoints;
        var group = endpoints.MapGroup("/api/weddings/{weddingId:guid}/receptions/{receptionId:guid}/demo-rsvp")
            .RequireAuthorization().WithTags("Demo RSVP").AddEndpointFilter<ReceptionScopeFilter>();
        group.MapPost("", async (Guid weddingId, Guid receptionId, StartDemoRsvp input, DemoRsvpJob job,
            InviteMeDbContext db, RsvpHandler rsvps, ICurrentUser user, CancellationToken ct) =>
        {
            await RequireOwner(db, user, weddingId, ct);
            var status = await job.StartAsync(weddingId, receptionId, user.UserId!.Value, input, db, rsvps, ct);
            return Results.Accepted($"/api/weddings/{weddingId}/receptions/{receptionId}/demo-rsvp", status);
        }).WithName("StartDemoRsvpJob").Produces<DemoRsvpProgress>(202).ProducesProblem(403).ProducesProblem(409);
        group.MapGet("", async (Guid weddingId, Guid receptionId, DemoRsvpJob job, InviteMeDbContext db,
            ICurrentUser user, CancellationToken ct) =>
        {
            await RequireOwner(db, user, weddingId, ct);
            job.RequireEnabled(weddingId);
            return job.Get(weddingId, receptionId);
        }).WithName("GetDemoRsvpJob").Produces<DemoRsvpProgress>().ProducesProblem(403);
        return endpoints;
    }

    private static async Task RequireOwner(InviteMeDbContext db, ICurrentUser user, Guid weddingId, CancellationToken ct)
    {
        if (user.UserId is null || !await db.Weddings.AnyAsync(x => x.Id == weddingId && x.OwnerUserId == user.UserId && x.Status != "DELETING", ct))
            throw new ApplicationProblemException(ProblemKind.Forbidden, "DEMO_OWNER_REQUIRED", "Only the wedding owner can run or inspect this demo.");
    }
}
