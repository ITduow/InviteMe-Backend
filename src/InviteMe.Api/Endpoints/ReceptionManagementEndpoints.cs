using InviteMe.Application.Features.Weddings.Receptions;

namespace InviteMe.Api.Endpoints;

internal static class ReceptionManagementEndpoints
{
    public static IEndpointRouteBuilder MapReceptionManagement(this IEndpointRouteBuilder endpoints, IConfiguration configuration)
    {
        // Reception management is enabled by default; permanent deletion has separate gates.
        var group = endpoints.MapGroup("/api/weddings/{weddingId:guid}/receptions").RequireAuthorization().WithTags("Receptions");
        var recovery = endpoints.MapGroup("/api/weddings/{weddingId:guid}/receptions").RequireAuthorization().WithTags("Receptions");
        group.AddEndpointFilter(async (context, next) => configuration.GetValue("MultiReception:Enabled", true)
            ? await next(context)
            : Results.NotFound());
        group.MapGet("", (Guid weddingId, ReceptionManagementHandler handler, CancellationToken ct) => handler.ListAsync(weddingId, ct));
        group.MapGet("/overview-metrics", (Guid weddingId, ReceptionManagementHandler handler, CancellationToken ct) => handler.GetOverviewMetricsAsync(weddingId, ct));
        group.MapGet("/{receptionId:guid}", (Guid weddingId, Guid receptionId, ReceptionManagementHandler handler, CancellationToken ct) => handler.GetAsync(weddingId, receptionId, ct));
        group.MapPost("", async (Guid weddingId, CreateReception input, ReceptionManagementHandler handler, CancellationToken ct) =>
        {
            var row = await handler.CreateAsync(weddingId, input, ct);
            return Results.Created($"/api/weddings/{weddingId}/receptions/{row.Id}", row);
        });
        group.MapPut("/{receptionId:guid}", (Guid weddingId, Guid receptionId, UpdateReception input, ReceptionManagementHandler handler, CancellationToken ct) => handler.UpdateAsync(weddingId, receptionId, input, ct));
        group.MapPost("/{receptionId:guid}/impact-preview", (Guid weddingId, Guid receptionId, UpdateReception input, ReceptionManagementHandler handler, CancellationToken ct) => handler.PreviewUpdateImpactAsync(weddingId, receptionId, input, ct));
        group.MapPut("/{receptionId:guid}/rsvp-window", (Guid weddingId, Guid receptionId, SetReceptionRsvp input, ReceptionManagementHandler handler, CancellationToken ct) => handler.SetRsvpAsync(weddingId, receptionId, input, ct));
        group.MapGet("/{receptionId:guid}/finalization-preview", (Guid weddingId, Guid receptionId, ReceptionManagementHandler handler, CancellationToken ct) => handler.PreviewFinalizeAsync(weddingId, receptionId, ct));
        group.MapPost("/{receptionId:guid}/start-reception", (Guid weddingId, Guid receptionId, StartReception input, ReceptionManagementHandler handler, CancellationToken ct) => handler.StartAsync(weddingId, receptionId, input, ct));
        group.MapPost("/{receptionId:guid}/finalize", (Guid weddingId, Guid receptionId, FinalizeReception input, ReceptionManagementHandler handler, CancellationToken ct) => handler.FinalizeAsync(weddingId, receptionId, input, ct));
        group.MapGet("/{receptionId:guid}/summary", (Guid weddingId, Guid receptionId, ReceptionManagementHandler handler, CancellationToken ct) => handler.GetSummaryAsync(weddingId, receptionId, ct));
        group.MapDelete("/{receptionId:guid}", async (Guid weddingId, Guid receptionId, ReceptionManagementHandler handler, CancellationToken ct) =>
        {
            await handler.RejectDeletionAsync(weddingId, receptionId, ct);
            return Results.NoContent();
        });
        recovery.MapGet("/{receptionId:guid}/deletion-operation", async (Guid weddingId, Guid receptionId, ReceptionDeletionHandler handler, CancellationToken ct) => { var operation = await handler.LatestAsync(weddingId, receptionId, ct); return operation is null ? Results.Content("null", "application/json") : Results.Ok(operation); });
        recovery.MapPost("/{receptionId:guid}/deletion-operations/{operationId:guid}/retry", (Guid weddingId, Guid receptionId, Guid operationId, ReceptionDeletionHandler handler, CancellationToken ct) => handler.RetryScopedAsync(weddingId, receptionId, operationId, ct));
        group.MapGet("/{receptionId:guid}/deletion-preview", (Guid weddingId, Guid receptionId, ReceptionDeletionHandler handler, CancellationToken ct) => handler.PreviewAsync(weddingId, receptionId, ct));
        group.MapPost("/{receptionId:guid}/deletions", async (Guid weddingId, Guid receptionId, DeleteReception input,
            [Microsoft.AspNetCore.Mvc.FromHeader(Name = "Idempotency-Key")] string? key, ReceptionDeletionHandler handler, CancellationToken ct) =>
            Results.Json(await handler.RequestAsync(weddingId, receptionId, key, input, ct), statusCode: 202));
        recovery.MapGet("/deletion-operations/{operationId:guid}", (Guid weddingId, Guid operationId, ReceptionDeletionHandler handler, CancellationToken ct) => handler.GetAsync(weddingId, operationId, ct));
        recovery.MapPost("/deletion-operations/{operationId:guid}/retry", (Guid weddingId, Guid operationId, ReceptionDeletionHandler handler, CancellationToken ct) => handler.RetryAsync(weddingId, operationId, ct));
        recovery.MapPost("/deletion-operations/{operationId:guid}/reconcile", (Guid weddingId, Guid operationId, ResolveReceptionDispatch input, ReceptionDeletionHandler handler, CancellationToken ct) => handler.ResolveAsync(weddingId, operationId, input, ct));
        return endpoints;
    }
}
