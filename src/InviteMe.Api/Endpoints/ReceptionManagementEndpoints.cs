using InviteMe.Application.Features.Weddings.Receptions;

namespace InviteMe.Api.Endpoints;

internal static class ReceptionManagementEndpoints
{
    public static IEndpointRouteBuilder MapReceptionManagement(this IEndpointRouteBuilder endpoints, IConfiguration configuration)
    {
        // Keep the incomplete rollout off by default for every deployed client/worker combination.
        var group = endpoints.MapGroup("/api/weddings/{weddingId:guid}/receptions").RequireAuthorization().WithTags("Receptions");
        group.AddEndpointFilter(async (context, next) => configuration.GetValue<bool>("MultiReception:Enabled")
            ? await next(context)
            : Results.NotFound());
        group.MapGet("", (Guid weddingId, ReceptionManagementHandler handler, CancellationToken ct) => handler.ListAsync(weddingId, ct));
        group.MapGet("/{receptionId:guid}", (Guid weddingId, Guid receptionId, ReceptionManagementHandler handler, CancellationToken ct) => handler.GetAsync(weddingId, receptionId, ct));
        group.MapPost("", async (Guid weddingId, CreateReception input, ReceptionManagementHandler handler, CancellationToken ct) =>
        {
            var row = await handler.CreateAsync(weddingId, input, ct);
            return Results.Created($"/api/weddings/{weddingId}/receptions/{row.Id}", row);
        });
        group.MapPut("/{receptionId:guid}", (Guid weddingId, Guid receptionId, UpdateReception input, ReceptionManagementHandler handler, CancellationToken ct) => handler.UpdateAsync(weddingId, receptionId, input, ct));
        group.MapDelete("/{receptionId:guid}", async (Guid weddingId, Guid receptionId, ReceptionManagementHandler handler, CancellationToken ct) =>
        {
            await handler.RejectDeletionAsync(weddingId, receptionId, ct);
            return Results.NoContent();
        });
        return endpoints;
    }
}
