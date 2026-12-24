using InviteMe.Application.Features.Guests.Access;
using InviteMe.Application.Features.Guests.Reception;

namespace InviteMe.Api.Endpoints;

/// <summary>
/// Guest06 (personal QR) and Guest07 (table lookup) on the planning-v2 guests. Guest routes use the invitation token of
/// planning_guests; host routes need a JWT and a wedding permission.
/// </summary>
internal static class GuestAccessEndpoints
{
    public static IServiceCollection AddGuestAccessApi(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(new GuestLinkOptions(configuration["Frontend:Url"] ?? "http://localhost:3000"));
        return services;
    }

    public static IEndpointRouteBuilder MapGuestAccess(this IEndpointRouteBuilder endpoints)
    {
        // Same rate-limit policy and tag as the public invitation page.
        var guest = endpoints.MapGroup("/api/guest-invitations/{token}").AllowAnonymous().RequireRateLimiting("guest-invitation")
            .WithTags("Guest Invitation");
        guest.MapGet("/qr", async (string token, GuestAccessHandler h, HttpContext http, CancellationToken ct,
                string format = "svg", bool download = false) =>
            {
                var qr = await h.QrAsync(token, new PersonalQrQuery(format, download), ct);
                http.Response.Headers.CacheControl = "no-store"; // the image carries the guest's token
                http.Response.Headers["Referrer-Policy"] = "no-referrer";
                return Results.File(qr.Content, qr.ContentType, qr.DownloadName);
            })
            .WithName("GetGuestInvitationQr")
            .WithSummary("Personal QR of the invitation link (svg by default, ?format=png, ?download=true to save or print). 404 until the invitation is published.")
            .Produces(StatusCodes.Status200OK, contentType: "image/svg+xml").ProducesValidationProblem().ProducesProblem(StatusCodes.Status404NotFound);
        guest.MapGet("/seats", async (string token, GuestAccessHandler h, HttpContext http, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                return await h.PublicSeatsAsync(token, ct);
            })
            .WithName("GetGuestInvitationSeats")
            .WithSummary("Tables of this invitation's places with their RSVP status (PENDING, USED, UNUSED). published=false and no seats until the couple publishes the seating plan; an UNUSED place shows no table. 404 until the invitation is published.")
            .Produces<GuestSeatsDto>().ProducesProblem(StatusCodes.Status404NotFound);
        guest.MapGet("/seating-map", async (string token, GuestAccessHandler h, HttpContext http, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                http.Response.Headers["Referrer-Policy"] = "no-referrer";
                return await h.PublicSeatingMapAsync(token, ct);
            })
            .WithName("GetGuestInvitationSeatingMap")
            .WithSummary("Read-only interactive seating floor map for the guest's published reception(s). Highlights only this invitation's table(s) and seats with zero PII from other tables.")
            .Produces<GuestSeatingMapDto>().ProducesProblem(StatusCodes.Status404NotFound);

        var host = endpoints.MapGroup("/api/weddings/{weddingId:guid}/guest-planning").RequireAuthorization().WithTags("Guest Planning v2");
        MapSeatingPublicationRoutes(host, "");
        var receptionSeating = endpoints.MapGroup("/api/weddings/{weddingId:guid}/receptions/{receptionId:guid}/guest-planning")
            .RequireAuthorization().WithTags("Reception Seating").AddEndpointFilter<ReceptionScopeFilter>();
        MapSeatingPublicationRoutes(receptionSeating, "Reception");

        // Cohost04/Cohost05: reception counter. CHECKIN_MANAGE covers every guest of the wedding, whatever the co-host's guest groups.
        MapCheckInRoutes(endpoints.MapGroup("/api/weddings/{weddingId:guid}/guest-planning").RequireAuthorization().WithTags("Reception (Check-in)"), "");
        MapCheckInRoutes(endpoints.MapGroup("/api/weddings/{weddingId:guid}/receptions/{receptionId:guid}/guest-planning")
            .RequireAuthorization().AddEndpointFilter<ReceptionScopeFilter>().WithTags("Reception Check-in"), "Reception");
        return endpoints;
    }

    private static void MapSeatingPublicationRoutes(RouteGroupBuilder group, string namePrefix)
    {
        group.MapGet("/seating-plan/publication", (Guid weddingId, GuestAccessHandler h, CancellationToken ct) => h.PublicationAsync(weddingId, ct))
            .WithName(namePrefix + "GetSeatingPublication").WithSummary("Whether guests can see their tables (SEATING_VIEW).")
            .Produces<SeatingPublicationDto>().ProducesProblem(StatusCodes.Status403Forbidden);
        group.MapPost("/seating-plan/publish", (Guid weddingId, GuestAccessHandler h, CancellationToken ct) => h.SetPublishedAsync(weddingId, true, ct))
            .WithName(namePrefix + "PublishSeatingPlan")
            .WithSummary("Show tables to guests (wedding-wide SEATING_EDIT). The plan stays editable; guests always see the latest seats.")
            .Produces<SeatingPublicationDto>().ProducesProblem(StatusCodes.Status403Forbidden).ProducesProblem(StatusCodes.Status422UnprocessableEntity);
        group.MapDelete("/seating-plan/publish", (Guid weddingId, GuestAccessHandler h, CancellationToken ct) => h.SetPublishedAsync(weddingId, false, ct))
            .WithName(namePrefix + "UnpublishSeatingPlan").WithSummary("Hide tables from guests again (wedding-wide SEATING_EDIT).")
            .Produces<SeatingPublicationDto>().ProducesProblem(StatusCodes.Status403Forbidden).ProducesProblem(StatusCodes.Status422UnprocessableEntity);
    }
    private static void MapCheckInRoutes(RouteGroupBuilder group, string namePrefix)
    {
        group.MapGet("/seat-lookup", (Guid weddingId, string code, GuestAccessHandler h, CancellationToken ct) =>
                h.LookupAsync(weddingId, new SeatLookupQuery(code), ct))
            .WithName(namePrefix + "LookupGuestSeats")
            .WithSummary("Scanned QR link or token -> recipient, per-place RSVP state, check-in policy and seating. Read only: it never checks in.")
            .Produces<SeatLookupDto>().ProducesValidationProblem().ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        group.MapGet("/arrivals", (Guid weddingId, ReceptionArrivalHandler handler, CancellationToken ct, int page = 1) => handler.ListAsync(weddingId, page, ct));
        group.MapPost("/arrivals", (Guid weddingId, RecordArrival input, ReceptionArrivalHandler handler, CancellationToken ct) => handler.RecordAsync(weddingId, input, ct));
        group.MapPut("/arrivals/{arrivalId:guid}", (Guid weddingId, Guid arrivalId, ChangeArrival input, ReceptionArrivalHandler handler, CancellationToken ct) => handler.ChangeAsync(weddingId, arrivalId, input, ct));
        group.MapPost("/arrivals/{arrivalId:guid}/admit", (Guid weddingId, Guid arrivalId, AdmitArrival input, ReceptionArrivalHandler handler, CancellationToken ct) => handler.AdmitAsync(weddingId, arrivalId, input, ct));
        group.MapDelete("/arrivals/{arrivalId:guid}", async (Guid weddingId, Guid arrivalId, int expectedVersion, string reason, ReceptionArrivalHandler handler, CancellationToken ct) =>
        { await handler.DeleteAsync(weddingId, arrivalId, expectedVersion, reason, ct); return Results.NoContent(); });
        group.MapPost("/arrivals/{arrivalId:guid}/admit-walk-in", (Guid weddingId, Guid arrivalId, AdmitArrival input, ReceptionArrivalHandler handler, CancellationToken ct) => handler.AdmitWalkInAsync(weddingId, arrivalId, input, ct));
        group.MapPut("/arrivals/{arrivalId:guid}/table", (Guid weddingId, Guid arrivalId, AssignArrivalTable input, ReceptionArrivalHandler handler, CancellationToken ct) => handler.AssignTableAsync(weddingId, arrivalId, input, ct));
        group.MapPost("/reserve-tables/{tableId:guid}/open", async (Guid weddingId, Guid tableId, ReceptionArrivalHandler handler, CancellationToken ct) =>
        { await handler.OpenTableAsync(weddingId, tableId, ct); return Results.NoContent(); });
        group.MapGet("/reception/search", (Guid weddingId, string q, ReceptionHandler h, CancellationToken ct) =>
                h.SearchAsync(weddingId, new ReceptionSearchQuery(q), ct))
            .WithName(namePrefix + "SearchReceptionGuests")
            .WithSummary("Guest without QR: name (accents ignored) or phone -> up to 20 invitations with tables and check-in count. No contact details.")
            .Produces<IReadOnlyList<ReceptionGuestDto>>().ProducesValidationProblem().ProducesProblem(StatusCodes.Status403Forbidden);
        group.MapPost("/check-ins", (Guid weddingId, CheckInGuests input, ReceptionHandler h, CancellationToken ct) =>
                h.CheckInAsync(weddingId, input, ct))
            .WithName(namePrefix + "CheckInGuests")
            .WithSummary("Confirm eligible places only. The latest RSVP and REQUIRED/OPTIONAL policy are rechecked in the transaction; declined places are always blocked.")
            .Produces<CheckInResultDto>().ProducesValidationProblem().ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status422UnprocessableEntity);
        group.MapPost("/walk-ins", async (Guid weddingId, AddWalkIn input,
                [Microsoft.AspNetCore.Mvc.FromHeader(Name = "Idempotency-Key")] string? idempotencyKey, ReceptionHandler h, CancellationToken ct) =>
            {
                var result = await h.WalkInAsync(weddingId, idempotencyKey, input, ct);
                return Results.Ok(result);
            })
            .WithName(namePrefix + "AddWalkIn")
            .WithSummary("Add companions to an existing eligible invitation, or create an uninvited walk-in when enabled and WALK_IN_MANAGE is granted. Capacity cannot be overridden. Requires an Idempotency-Key header.")
            .Produces<WalkInResultDto>().ProducesValidationProblem().ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status422UnprocessableEntity);
        group.MapPost("/check-ins/{placeId:guid}/void", (Guid weddingId, Guid placeId, VoidCheckIn input, ReceptionHandler h, CancellationToken ct) =>
                h.VoidAsync(weddingId, placeId, input, ct))
            .WithName(namePrefix + "VoidCheckIn")
            .WithSummary("Undo a check-in made by mistake (reason required, audited). A walk-in person stops attending and frees the capacity.")
            .Produces<VoidCheckInResultDto>().ProducesValidationProblem().ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);
        group.MapPost("/guests/{guestId:guid}/release-seats", (Guid weddingId, Guid guestId, ReleaseSeats input, ReceptionHandler h, CancellationToken ct) =>
                h.ReleaseSeatsAsync(weddingId, guestId, input, ct))
            .WithName(namePrefix + "ReleaseAbsentGuestSeats")
            .WithSummary("Settle the real head count: people who did not come lose their seat and capacity. The RSVP answer stays; checking them in later takes it back.")
            .Produces<ReleaseSeatsResultDto>().ProducesValidationProblem().ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status422UnprocessableEntity);
        group.MapGet("/check-ins/summary", (Guid weddingId, ReceptionHandler h, CancellationToken ct) => h.SummaryAsync(weddingId, ct))
            .WithName(namePrefix + "GetCheckInSummary")
            .WithSummary("Actual attendance, RSVP snapshot, check-in method, unassigned seats and totals by side. Refetch on GuestCheckedIn.")
            .Produces<CheckInSummaryDto>().ProducesProblem(StatusCodes.Status403Forbidden);
        group.MapGet("/check-ins/export.xlsx", async (Guid weddingId, ReceptionHandler h, HttpContext http, CancellationToken ct) =>
            {
                var file = await h.ExportExcelAsync(weddingId, ct);
                http.Response.Headers.CacheControl = "no-store";
                return Results.File(file.Content, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", file.FileName);
            })
            .WithName(namePrefix + "ExportCheckInsExcel")
            .WithSummary("Export reception check-in report (.xlsx).")
            .Produces(StatusCodes.Status200OK, contentType: "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet")
            .ProducesProblem(StatusCodes.Status403Forbidden);
    }

}
