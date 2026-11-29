using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Application.Ports.Authorization;
using InviteMe.Domain.Weddings;
using InviteMe.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.Api.Endpoints;

internal sealed class ReceptionScopeFilter : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var services = context.HttpContext.RequestServices;
        var scope = services.GetRequiredService<ReceptionExecutionContext>();
        if (!scope.Enabled) return Results.NotFound();
        var weddingId = Guid.Parse(context.HttpContext.Request.RouteValues["weddingId"]!.ToString()!);
        var receptionId = Guid.Parse(context.HttpContext.Request.RouteValues["receptionId"]!.ToString()!);
        await services.GetRequiredService<IWeddingPermissionService>().RequireAsync(weddingId, WeddingPermission.WEDDING_VIEW, context.HttpContext.RequestAborted);
        var db = services.GetRequiredService<InviteMeDbContext>();
        var reception = await db.Set<WeddingReception>().AsNoTracking().SingleOrDefaultAsync(x =>
            x.WeddingId == weddingId && x.Id == receptionId, context.HttpContext.RequestAborted);
        if (reception is null) throw new ApplicationProblemException(ProblemKind.NotFound, "RECEPTION_NOT_FOUND", "Reception was not found.");
        if (reception.Status != WeddingReceptionStatus.ACTIVE)
            throw new ApplicationProblemException(ProblemKind.Conflict, "RECEPTION_DELETING", "Reception is being deleted.");
        scope.Bind(weddingId, receptionId);
        return await next(context);
    }
}
