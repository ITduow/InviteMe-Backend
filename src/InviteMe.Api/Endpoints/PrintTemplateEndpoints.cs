using InviteMe.Api.Authorization;
using InviteMe.Domain.Weddings;
using InviteMe.Application.Features.Invitations.PrintDesigns;
using InviteMe.Application.Features.Weddings.Setup;
using Microsoft.AspNetCore.Mvc;

namespace InviteMe.Api.Endpoints;

internal static class PrintTemplateEndpoints
{
    public static IEndpointRouteBuilder MapPrintTemplates(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/print-templates", async (string cardType, string size, PrintTemplateHandler handler, CancellationToken ct) =>
                Results.Ok(await handler.ListPublishedAsync(cardType, size, ct)))
            .AllowAnonymous().WithTags("Templates").WithName("ListPublicPrintTemplates")
            .WithSummary("List the published paper cards available in one card type and size.")
            .Produces<IReadOnlyList<PublicPrintTemplateDto>>().ProducesProblem(StatusCodes.Status400BadRequest);

        var group = endpoints.MapGroup("/api/admin/print-templates").WithTags("Platform Administration")
            .RequireAuthorization("PlatformAdmin");

        group.MapGet("", async (PrintTemplateHandler handler, CancellationToken ct) => Results.Ok(await handler.ListAsync(ct)))
            .RequireAuthorization(AdminPolicyNames.TemplatesView).WithName("ListAdminPrintTemplates")
            .WithSummary("List every paper card template, hidden ones included.")
            .Produces<IReadOnlyList<PrintTemplateSummaryDto>>();

        group.MapGet("/{templateId:guid}", async (Guid templateId, PrintTemplateHandler handler, CancellationToken ct) =>
                Results.Ok(await handler.GetAsync(templateId, ct)))
            .RequireAuthorization(AdminPolicyNames.TemplatesView).WithName("GetAdminPrintTemplate")
            .WithSummary("Get the draft of a paper card template with all its layouts.")
            .Produces<PrintTemplateDto>().ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("", async (CreatePrintTemplate input, PrintTemplateHandler handler, CancellationToken ct) =>
            {
                var created = await handler.CreateAsync(input, ct);
                return Results.Created($"/api/admin/print-templates/{created.Id}", created);
            })
            .RequireAuthorization(AdminPolicyNames.TemplatesManage).WithName("CreateAdminPrintTemplate")
            .WithSummary("Create a hidden paper card template, from another one or from the layouts sent.")
            .Produces<PrintTemplateDto>(StatusCodes.Status201Created).ProducesProblem(StatusCodes.Status400BadRequest);

        group.MapPut("/{templateId:guid}", async (Guid templateId, SavePrintTemplate input, PrintTemplateHandler handler, CancellationToken ct) =>
                Results.Ok(await handler.SaveAsync(templateId, input, ct)))
            .RequireAuthorization(AdminPolicyNames.TemplatesManage).WithName("SaveAdminPrintTemplate")
            .WithSummary("Save the draft. Couples keep seeing the published copy until it is published again.")
            .Produces<PrintTemplateDto>().ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/{templateId:guid}/publish", async (Guid templateId, PrintTemplateHandler handler, CancellationToken ct) =>
                Results.Ok(await handler.PublishAsync(templateId, ct)))
            .RequireAuthorization(AdminPolicyNames.TemplatesManage).WithName("PublishAdminPrintTemplate")
            .WithSummary("Show the saved draft to couples.")
            .Produces<PrintTemplateDto>().ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        group.MapPut("/{templateId:guid}/visibility", async (Guid templateId, SetPrintTemplateVisibility input, PrintTemplateHandler handler, CancellationToken ct) =>
                Results.Ok(await handler.SetVisibleAsync(templateId, input.Visible, ct)))
            .RequireAuthorization(AdminPolicyNames.TemplatesManage).WithName("SetAdminPrintTemplateVisibility")
            .WithSummary("Hide a published template or show it again.")
            .Produces<PrintTemplateDto>().ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        group.MapPost("/{templateId:guid}/assets", async (Guid templateId, [FromForm] AdminTemplateAssetForm form,
                PrintTemplateHandler handler, IWeddingMediaStorage media, CancellationToken ct) =>
            {
                await handler.GetAsync(templateId, ct);
                return await TemplateAssetUpload.SaveAsync(templateId, form.File, media, ct);
            })
            .DisableAntiforgery().RequireRateLimiting("wedding-cover-upload")
            .WithMetadata(new RequestSizeLimitAttribute(UploadLimits.MaxImageRequestBytes),
                new RequestFormLimitsAttribute { MultipartBodyLengthLimit = UploadLimits.MaxImageRequestBytes })
            .RequireAuthorization(AdminPolicyNames.TemplatesManage).WithName("UploadAdminPrintTemplateAsset")
            .WithSummary("Upload a picture that every couple using the template may print.");

        return endpoints;
    }
}

internal static class TemplateAssetUpload
{
    public static async Task<IResult> SaveAsync(Guid templateId, IFormFile? file, IWeddingMediaStorage media, CancellationToken ct)
    {
        if (file is null || file.Length is <= 0 or > UploadLimits.MaxImageBytes)
            return Results.BadRequest(new { code = "TEMPLATE_ASSET_INVALID" });
        await using var input = file.OpenReadStream();
        using var buffer = new MemoryStream();
        await input.CopyToAsync(buffer, ct);
        buffer.Position = 0;
        var detected = await WeddingCoverImage.DetectAsync(buffer, ct);
        var stored = await media.SaveAsync(templateId, detected.Content, detected.Extension, ct);
        return Results.Ok(new { src = $"/media/template-assets/{templateId:N}/{stored.Key}", name = file.FileName });
    }
}
