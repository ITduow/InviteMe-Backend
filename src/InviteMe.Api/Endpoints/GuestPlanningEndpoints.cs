using InviteMe.Application.Features.Guests.Planning;
using Microsoft.AspNetCore.Mvc;
using InviteMe.Application.Features.Seating.Planning;

namespace InviteMe.Api.Endpoints;

internal static class GuestPlanningEndpoints
{
    public static IEndpointRouteBuilder MapGuestPlanning(this IEndpointRouteBuilder endpoints)
    {
        var g = endpoints.MapGroup("/api/weddings/{weddingId:guid}/guest-planning")
            .RequireAuthorization().WithTags("Guest Planning v2");
        MapGuestRoutes(g, "");
        MapSeatingRoutes(g);
        var receptions = endpoints.MapGroup("/api/weddings/{weddingId:guid}/receptions/{receptionId:guid}/guest-planning")
            .RequireAuthorization().WithTags("Reception Guests").AddEndpointFilter<ReceptionScopeFilter>();
        MapGuestRoutes(receptions, "Reception");
        MapSeatingRoutes(receptions);
        return endpoints;
    }

    private static void MapGuestRoutes(RouteGroupBuilder g, string namePrefix)
    {
        g.MapGet("/capacity", (Guid weddingId, GuestPlanningHandler handler, CancellationToken ct) => handler.CapacityAsync(weddingId, ct));
        g.MapGet("/manual-capacity", (Guid weddingId, GuestPlanningHandler handler, CancellationToken ct) => handler.ManualCapacityAsync(weddingId, ct));
        g.MapPost("/guests", async (Guid weddingId, CreatePlanningGuest input,
            [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
            GuestPlanningHandler handler, HttpContext http, CancellationToken ct) =>
        {
            var outcome = await handler.CreateAsync(weddingId, idempotencyKey, input, ct);
            return outcome.Replayed
                ? Results.Ok(outcome.Guest)
                : Results.Created($"{http.Request.Path}/{outcome.Guest.Id}", outcome.Guest);
        }).WithName(namePrefix + "CreatePlanningGuest")
            .Produces<PlanningGuestDto>(201).Produces<PlanningGuestDto>(200)
            .ProducesValidationProblem().ProducesProblem(403).ProducesProblem(404).ProducesProblem(409);
        g.MapPost("/imports/check", (Guid weddingId, PlanningImport input, GuestPlanningHandler handler, CancellationToken ct) =>
            handler.CheckImportAsync(weddingId, input, ct)).Produces<PlanningImportPreview>();
        g.MapGet("/imports/tasks", (Guid weddingId, GuestPlanningHandler handler, CancellationToken ct) => handler.ImportTasksAsync(weddingId, ct));
        g.MapPut("/imports/tasks/{taskId:guid}", async (Guid weddingId, Guid taskId, bool resolved, GuestPlanningHandler handler, CancellationToken ct) =>
        { await handler.ResolveImportTaskAsync(weddingId, taskId, resolved, ct); return Results.NoContent(); });
        g.MapPost("/imports", async (Guid weddingId, PlanningImport input, [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
            GuestPlanningHandler handler, HttpContext http, CancellationToken ct) =>
        {
            var outcome = await handler.ImportAsync(weddingId, idempotencyKey, input, ct);
            if (outcome.Result is null) return Results.UnprocessableEntity(new { code = "IMPORT_VALIDATION_FAILED", errors = outcome.Errors });
            return outcome.Replayed ? Results.Ok(outcome.Result) : Results.Created($"{http.Request.Path.Value![..^8]}/guests", outcome.Result);
        }).Produces<PlanningImportResult>(201).Produces<PlanningImportResult>(200).Produces(422);
        g.MapPost("/copy/preview", (Guid weddingId, CopyGuestsRequest input, GuestPlanningHandler handler, CancellationToken ct) =>
            handler.PreviewCopyAsync(weddingId, input, ct))
            .WithName(namePrefix + "PreviewCopyPlanningGuests")
            .Produces<CopyGuestsPreviewDto>().ProducesValidationProblem().ProducesProblem(403).ProducesProblem(404).ProducesProblem(422);
        g.MapPost("/copy", async (Guid weddingId, CopyGuestsRequest input, [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
            GuestPlanningHandler handler, HttpContext http, CancellationToken ct) =>
        {
            var outcome = await handler.CopyAsync(weddingId, idempotencyKey, input, ct);
            return outcome.Replayed
                ? Results.Ok(outcome.Result)
                : Results.Created($"{http.Request.Path.Value![..^5]}/guests", outcome.Result);
        }).WithName(namePrefix + "CopyPlanningGuests")
            .Produces<CopyGuestsResultDto>(201).Produces<CopyGuestsResultDto>(200)
            .ProducesValidationProblem().ProducesProblem(403).ProducesProblem(404).ProducesProblem(409).ProducesProblem(422);
        g.MapGet("/guests/export", async (Guid weddingId, GuestPlanningHandler handler, CancellationToken ct,
            string? search = null, string? side = null, InviteMe.Domain.Guests.GuestGroupKind? group = null, bool archivedOnly = false) =>
        {
            var csv = await handler.ExportCsvAsync(weddingId, new(1, 1000, search, side, group, archivedOnly), ct);
            var bytes = System.Text.Encoding.UTF8.GetPreamble().Concat(System.Text.Encoding.UTF8.GetBytes(csv)).ToArray();
            return Results.File(bytes, "text/csv; charset=utf-8", $"khach-moi-{weddingId:N}.csv");
        }).WithName(namePrefix + "ExportPlanningGuests");
        g.MapGet("/guests", async (Guid weddingId, GuestPlanningHandler handler,
            CancellationToken ct, int page = 1, int pageSize = 20, string? search = null, string? side = null,
            InviteMe.Domain.Guests.GuestGroupKind? group = null, bool archivedOnly = false) =>
        {
            return await handler.ListAsync(weddingId, new(page, pageSize, search, side, group, archivedOnly), ct);
        });
        g.MapPost("/wedding-guests/{weddingGuestId:guid}/members", (Guid weddingId, Guid weddingGuestId,
            CreatePartyMember input, GuestPlanningHandler handler, CancellationToken ct) =>
            handler.CreatePartyMemberAsync(weddingId, weddingGuestId, input, ct));
        g.MapGet("/wedding-guests", (Guid weddingId, GuestPlanningHandler handler, CancellationToken ct,
            int page = 1, int pageSize = 20, string? search = null, string? side = null,
            InviteMe.Domain.Guests.GuestGroupKind? group = null, Guid? receptionId = null, string? status = null,
            string? delivery = null) =>
            handler.ListWeddingGuestsAsync(weddingId, page, pageSize, search, side, group, receptionId, status, ct, delivery));
        g.MapPut("/wedding-guests/{weddingGuestId:guid}/receptions", (Guid weddingId, Guid weddingGuestId,
            SetWeddingGuestReceptions input, GuestPlanningHandler handler, CancellationToken ct) =>
            handler.SetWeddingGuestReceptionsAsync(weddingId, weddingGuestId, input, ct));
        g.MapPut("/wedding-guests/{weddingGuestId:guid}/member-reception", (Guid weddingId, Guid weddingGuestId,
            ToggleMemberReception input, GuestPlanningHandler handler, CancellationToken ct) =>
            handler.ToggleMemberReceptionAsync(weddingId, weddingGuestId, input, ct));
        g.MapGet("/wedding-guests/{partyId:guid}", (Guid weddingId, Guid partyId, GuestPlanningHandler h, CancellationToken ct) => h.GetPartyAsync(weddingId, partyId, ct));
        g.MapPut("/wedding-guests/{partyId:guid}/name", (Guid weddingId, Guid partyId, RenameParty input, GuestPlanningHandler h, CancellationToken ct) => h.RenamePartyAsync(weddingId, partyId, input, ct));
        g.MapPut("/wedding-guests/{partyId:guid}", (Guid weddingId, Guid partyId, UpdateParty input, GuestPlanningHandler h, CancellationToken ct) => h.UpdatePartyAsync(weddingId, partyId, input, ct));
        g.MapDelete("/wedding-guests/{partyId:guid}/members/{memberId:guid}", async (Guid weddingId, Guid partyId, Guid memberId, int expectedVersion, GuestPlanningHandler h, CancellationToken ct) => { await h.RemovePartyMemberAsync(weddingId, partyId, memberId, expectedVersion, ct); return Results.NoContent(); });
        g.MapGet("/groups", (Guid weddingId, GuestPlanningHandler handler, CancellationToken ct) =>
            handler.ListGroupsAsync(weddingId, ct));
        g.MapGet("/guests/{guestId:guid}", async (Guid weddingId, Guid guestId,
            GuestPlanningHandler handler, CancellationToken ct, bool includeArchived = false) =>
        {
            var detail = await handler.DetailAsync(weddingId, guestId, ct, includeArchived);
            var x = detail.Guest;
            return Results.Ok(new { x.Id, x.Version, x.RecipientName, x.Honorific,
                x.ExpectedPeople, x.Side, x.Group, x.Phone, x.Note, x.Email, x.ArchivedAt, x.PossibleDuplicate, x.ReceptionId,
                x.InvitationSent, x.HandDelivered, x.HandDeliveredAt, x.DeliveryPreference, x.PrintedExportedAt, x.LinkSharedAt, detail.Places });
        });
        g.MapPut("/guests/{guestId:guid}", async (Guid weddingId, Guid guestId, UpdatePlanningGuest input, GuestPlanningHandler handler, CancellationToken ct) =>
            Results.Ok(await handler.UpdateAsync(weddingId, guestId, input, ct)))
            .WithName(namePrefix + "UpdatePlanningGuest")
            .Produces<PlanningGuestDto>().ProducesValidationProblem().ProducesProblem(403).ProducesProblem(404).ProducesProblem(409);
        g.MapDelete("/guests/{guestId:guid}", async (Guid weddingId, Guid guestId, int expectedVersion,
            GuestPlanningHandler handler, CancellationToken ct) =>
            Results.Ok(await handler.ArchiveAsync(weddingId, guestId, expectedVersion, ct)))
            .WithName(namePrefix + "ArchivePlanningGuest")
            .Produces<ArchivePlanningGuestResult>().ProducesValidationProblem().ProducesProblem(403).ProducesProblem(404).ProducesProblem(409);
        g.MapPost("/guests/{guestId:guid}/restore", async (Guid weddingId, Guid guestId, int expectedVersion,
            GuestPlanningHandler handler, CancellationToken ct, bool confirmDuplicate = false) =>
            Results.Ok(await handler.RestoreAsync(weddingId, guestId, expectedVersion, ct, confirmDuplicate)))
            .WithName(namePrefix + "RestorePlanningGuest")
            .Produces<PlanningGuestDto>().ProducesValidationProblem().ProducesProblem(403).ProducesProblem(404).ProducesProblem(409);
        g.MapPost("/guests/{guestId:guid}/revoke-token", async (Guid weddingId, Guid guestId, RevokeGuestInvitationToken input,
            GuestPlanningHandler handler, CancellationToken ct) =>
            Results.Ok(await handler.RevokeInvitationTokenAsync(weddingId, guestId, input.ExpectedVersion, ct)))
            .WithName(namePrefix + "RevokePlanningGuestInvitationToken")
            .Produces<RevokeGuestInvitationTokenResultDto>().ProducesValidationProblem().ProducesProblem(403).ProducesProblem(404).ProducesProblem(409).ProducesProblem(422);
    }

    private static void MapSeatingRoutes(RouteGroupBuilder g)
    {
        g.MapPost("/seating-plan/arrange-preview", (Guid weddingId, ArrangeSeating input, PlanningSeatingHandler handler, CancellationToken ct) => handler.ArrangePreviewAsync(weddingId, input, ct));
        g.MapPost("/seating-plan/arrange-apply", (Guid weddingId, ArrangeSeating input, PlanningSeatingHandler handler, CancellationToken ct) => handler.ArrangeApplyAsync(weddingId, input, ct));
        g.MapPost("/seating-plan/generate-preview", (Guid weddingId, GenerateSeating input, PlanningSeatingHandler handler, CancellationToken ct) => handler.GeneratePreviewAsync(weddingId, input, ct));
        g.MapPost("/seating-plan/generate-apply", (Guid weddingId, GenerateSeating input, PlanningSeatingHandler handler, CancellationToken ct) => handler.GenerateApplyAsync(weddingId, input, ct));
        g.MapGet("/seating-plan", (Guid weddingId, PlanningSeatingHandler handler, CancellationToken ct) => handler.GetAsync(weddingId, ct));
        g.MapGet("/seating-plan/baseline", async (Guid weddingId, PlanningSeatingHandler handler, CancellationToken ct) =>
            await handler.GetBaselineAsync(weddingId, ct) is { } baseline
                ? Results.Ok(baseline)
                : Results.Ok(new { captured = false, baseline = (SeatingBaselineDto?)null }))
            .Produces<SeatingBaselineDto>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status403Forbidden);
        g.MapPost("/seating-plan/baseline", (Guid weddingId, CaptureSeatingBaseline? input, PlanningSeatingHandler handler, CancellationToken ct) =>
            handler.CaptureBaselineAsync(weddingId, input ?? new CaptureSeatingBaseline(), ct))
            .Produces<SeatingBaselineDto>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);
        g.MapGet("/seating-plan/comparison", (Guid weddingId, PlanningSeatingHandler handler, CancellationToken ct) =>
            handler.GetComparisonAsync(weddingId, ct))
            .Produces<SeatingComparisonDto>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status403Forbidden);
        g.MapGet("/seating-plan/export.xlsx", async (Guid weddingId, PlanningSeatingHandler handler, CancellationToken ct, bool includeComparison = true) =>
        {
            var file = await handler.ExportExcelAsync(weddingId, ct, includeComparison);
            return Results.File(file.Content, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", file.FileName);
        }).Produces(StatusCodes.Status200OK, contentType: "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet")
          .ProducesProblem(StatusCodes.Status403Forbidden);
        g.MapPatch("/seating-plan", (Guid weddingId, ChangePlanningSeating input, PlanningSeatingHandler handler, CancellationToken ct) => handler.ChangeAsync(weddingId, input, ct));
    }
}
