using InviteMe.Application.Features.Invitations.PrintedCards;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace InviteMe.Api.Endpoints;

internal static class PrintedInvitationCardEndpoints
{
    public static IEndpointRouteBuilder MapPrintedInvitationCards(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/weddings/{weddingId:guid}/receptions/{receptionId:guid}/invitations")
            .RequireAuthorization()
            .AddEndpointFilter<ReceptionScopeFilter>()
            .WithTags("Reception Invitations");

        group.MapGet("/print-cards/design-preview", async (
                Guid weddingId,
                Guid receptionId,
                PrintedInvitationCardHandler handler,
                HttpContext http,
                CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                return Results.Ok(await handler.GetDesignPreviewAsync(weddingId, receptionId, ct));
            })
            .WithName("GetPrintedInvitationDesignPreview")
            .WithSummary("Get the effective published invitation design and wording presets for printed card preview.")
            .Produces<PrintedInvitationDesignPreviewDto>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/print-cards", async (
                Guid weddingId,
                Guid receptionId,
                [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] ExportPrintedInvitationCards? input,
                PrintedInvitationCardHandler handler,
                HttpContext http,
                CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                return Results.Ok(await handler.ExportAsync(weddingId, receptionId, input, ct));
            })
            .WithName("ExportPrintedInvitationCards")
            .WithSummary("Export printed QR invitation cards for a published reception invitation.")
            .Produces<PrintedInvitationCardBatchDto>(StatusCodes.Status200OK)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        group.MapPut("/hand-delivery", async (
                Guid weddingId,
                Guid receptionId,
                SetInvitationHandDelivery input,
                PrintedInvitationCardHandler handler,
                CancellationToken ct) =>
                Results.Ok(await handler.SetHandDeliveryAsync(weddingId, receptionId, input, ct)))
            .WithName("SetInvitationHandDelivery")
            .WithSummary("Mark or unmark reception invitations as physically hand-delivered.")
            .Produces<InvitationHandDeliveryResultDto>(StatusCodes.Status200OK)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapGet("/delivery-summary", async (
                Guid weddingId,
                Guid receptionId,
                PrintedInvitationCardHandler handler,
                CancellationToken ct) =>
                Results.Ok(await handler.GetDeliverySummaryAsync(weddingId, receptionId, ct)))
            .WithName("GetInvitationDeliverySummary")
            .WithSummary("Get reception-scoped delivery summary across online (Email/SMS/Link) and printed QR card channels.")
            .Produces<InvitationDeliverySummaryDto>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPut("/delivery-preference", async (
                Guid weddingId,
                Guid receptionId,
                SetInvitationDeliveryPreference input,
                PrintedInvitationCardHandler handler,
                CancellationToken ct) =>
                Results.Ok(await handler.SetDeliveryPreferenceAsync(weddingId, receptionId, input, ct)))
            .WithName("SetInvitationDeliveryPreference")
            .WithSummary("Assign intended invitation delivery channel (ONLINE, PRINTED, BOTH, UNASSIGNED) to reception invitations.")
            .Produces<InvitationDeliveryPreferenceResultDto>(StatusCodes.Status200OK)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPut("/link-shared", async (
                Guid weddingId,
                Guid receptionId,
                SetInvitationLinkShared input,
                PrintedInvitationCardHandler handler,
                CancellationToken ct) =>
                Results.Ok(await handler.SetLinkSharedAsync(weddingId, receptionId, input, ct)))
            .WithName("SetInvitationLinkShared")
            .WithSummary("Mark or unmark reception invitations as manually shared via personal link (e.g. Zalo/Messenger).")
            .Produces<InvitationLinkSharedResultDto>(StatusCodes.Status200OK)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        return endpoints;
    }
}
