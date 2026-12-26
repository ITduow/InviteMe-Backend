using InviteMe.Application.Features.Invitations.Messaging;

namespace InviteMe.Api.Endpoints;

internal static class InvitationMessagingEndpoints
{
    public static IEndpointRouteBuilder MapInvitationMessaging(this IEndpointRouteBuilder endpoints)
    {
        MapRoutes(endpoints.MapGroup("/api/weddings/{weddingId:guid}/invitation-messages").RequireAuthorization().WithTags("InvitationMessagingEndpoints"), "");
        MapRoutes(endpoints.MapGroup("/api/weddings/{weddingId:guid}/receptions/{receptionId:guid}/invitation-messages")
            .RequireAuthorization().AddEndpointFilter<ReceptionScopeFilter>().WithTags("Reception invitation-messages"), "Reception");
        return endpoints;
    }
    private static void MapRoutes(RouteGroupBuilder group, string prefix)
    {
        group.MapGet("/draft", async (Guid weddingId, InvitationMessagingHandler handler, CancellationToken ct) =>
        {
            var draft = await handler.GetDraftAsync(weddingId, ct);
            return draft is null ? Results.Content("null", "application/json") : Results.Ok(draft);
        })
            .WithName(prefix + "GetInvitationMessageDraft").Produces<InvitationDraftDto>().ProducesProblem(403);
        group.MapPost("/draft/generate", async (Guid weddingId, GenerateInvitationDraft input, InvitationMessagingHandler handler, CancellationToken ct) =>
            Results.Ok(await handler.GenerateAsync(weddingId, input, ct)))
            .WithName(prefix + "GenerateInvitationMessageDraft").RequireRateLimiting("AiInvitationGeneration")
            .Produces<InvitationDraftDto>().ProducesValidationProblem()
            .ProducesProblem(403).ProducesProblem(429).ProducesProblem(502).ProducesProblem(503).ProducesProblem(504);
        group.MapPost("/draft/generate-sms", async (Guid weddingId, GenerateInvitationSmsDraft input, InvitationMessagingHandler handler, CancellationToken ct) =>
            Results.Ok(await handler.GenerateSmsAsync(weddingId, input, ct)))
            .WithName(prefix + "GenerateInvitationSmsDraft").RequireRateLimiting("AiInvitationGeneration")
            .Produces<InvitationDraftDto>().ProducesValidationProblem()
            .ProducesProblem(403).ProducesProblem(404).ProducesProblem(409).ProducesProblem(422).ProducesProblem(429).ProducesProblem(502).ProducesProblem(503).ProducesProblem(504);
        group.MapPost("/sms-preflight", async (Guid weddingId, PreviewInvitationSmsRecipients input,
            InvitationMessagingHandler handler, HttpContext http, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await handler.PreviewSmsRecipientsAsync(weddingId, input, ct));
        })
            .WithName(prefix + "PreviewInvitationSmsRecipients").Produces<InvitationSmsPreflightDto>().ProducesValidationProblem()
            .ProducesProblem(403).ProducesProblem(404).ProducesProblem(422);
        group.MapPut("/draft", async (Guid weddingId, SaveInvitationDraft input, InvitationMessagingHandler handler, CancellationToken ct) =>
            Results.Ok(await handler.SaveDraftAsync(weddingId, input, ct)))
            .WithName(prefix + "SaveInvitationMessageDraft").Produces<InvitationDraftDto>().ProducesValidationProblem().ProducesProblem(403).ProducesProblem(409);
        group.MapPost("/preview/{guestId:guid}", async (Guid weddingId, Guid guestId, InvitationMessagingHandler handler, HttpContext http, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await handler.PreviewAsync(weddingId, guestId, ct));
        }).WithName(prefix + "PreviewInvitationMessage").Produces<InvitationPreviewDto>().ProducesProblem(403).ProducesProblem(404);
        group.MapPost("/test-send/{guestId:guid}", async (Guid weddingId, Guid guestId, InvitationMessagingHandler handler, CancellationToken ct) =>
        {
            await handler.SendTestAsync(weddingId, guestId, ct);
            return Results.Accepted();
        }).WithName(prefix + "SendTestInvitationMessage").Produces(202).ProducesProblem(403).ProducesProblem(404).ProducesProblem(503);
        group.MapPost("/send", async (Guid weddingId, QueueInvitationBatch input,
            [Microsoft.AspNetCore.Mvc.FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
            InvitationMessagingHandler handler, HttpContext http, CancellationToken ct) =>
            {
                var batch = await handler.QueueAsync(weddingId, idempotencyKey, input, ct);
                return Results.Accepted($"{http.Request.Path.Value!.TrimEnd('/')[..^5]}/batches/{batch.Id}", batch);
            })
            .WithName(prefix + "QueueInvitationMessages").Produces<InvitationSendBatchDto>(202).ProducesValidationProblem()
            .ProducesProblem(403).ProducesProblem(404).ProducesProblem(409).ProducesProblem(422);
        group.MapGet("/batches", async (Guid weddingId, InvitationMessagingHandler handler, CancellationToken ct, int limit = 20) =>
            Results.Ok(await handler.ListBatchesAsync(weddingId, limit, ct)))
            .WithName(prefix + "ListInvitationSendBatches").Produces<IReadOnlyList<InvitationSendBatchSummaryDto>>().ProducesProblem(403);
        group.MapGet("/batches/{batchId:guid}", async (Guid weddingId, Guid batchId, InvitationMessagingHandler handler, CancellationToken ct) =>
            Results.Ok(await handler.BatchAsync(weddingId, batchId, ct)))
            .WithName(prefix + "GetInvitationSendBatch").Produces<InvitationSendBatchDto>().ProducesProblem(403).ProducesProblem(404);
        group.MapPost("/batches/{batchId:guid}/retry", async (Guid weddingId, Guid batchId, InvitationMessagingHandler handler, CancellationToken ct) =>
            Results.Ok(new { retried = await handler.RetryFailedAsync(weddingId, batchId, ct) }))
            .WithName(prefix + "RetryFailedInvitationMessages").ProducesProblem(403).ProducesProblem(404);
    }

}
