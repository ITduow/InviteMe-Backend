using InviteMe.Application.Features.Invitations.PrintDesigns;

namespace InviteMe.Api.Endpoints;

public static class PrintDesignEndpoints
{
    public static IEndpointRouteBuilder MapPrintDesigns(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/weddings/{weddingId:guid}/receptions/{receptionId:guid}/print-design")
            .RequireAuthorization()
            .AddEndpointFilter<ReceptionScopeFilter>()
            .WithTags("Reception Invitations");

        group.MapGet("", async (Guid weddingId, Guid receptionId, PrintDesignHandler handler, HttpContext http, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                return Results.Ok(await handler.GetAsync(weddingId, receptionId, ct));
            })
            .WithName("GetPrintDesigns")
            .WithSummary("Get the saved paper card designs of a reception with everything needed to preview them.")
            .Produces<PrintDesignWorkspaceDto>();

        group.MapPut("", async (Guid weddingId, Guid receptionId, SavePrintDesign input, PrintDesignHandler handler, CancellationToken ct) =>
                Results.Ok(await handler.SaveAsync(weddingId, receptionId, input, ct)))
            .WithName("SavePrintDesign")
            .WithSummary("Save the paper card draft of one card type and size.")
            .Produces<PrintDesignDto>().ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden).ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/finalize", async (Guid weddingId, Guid receptionId, FinalizePrintDesign input, PrintDesignHandler handler, CancellationToken ct) =>
                Results.Ok(await handler.FinalizeAsync(weddingId, receptionId, input, ct)))
            .WithName("FinalizePrintDesign")
            .WithSummary("Freeze the saved draft as the design used for printing.")
            .Produces<PrintDesignDto>().ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        group.MapPost("/copy", async (Guid weddingId, Guid receptionId, CopyPrintDesign input, PrintDesignHandler handler, CancellationToken ct) =>
                Results.Ok(await handler.CopyAsync(weddingId, receptionId, input, ct)))
            .WithName("CopyPrintDesign")
            .WithSummary("Copy the paper card draft of another reception.")
            .Produces<PrintDesignDto>().ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);

        return endpoints;
    }
}
