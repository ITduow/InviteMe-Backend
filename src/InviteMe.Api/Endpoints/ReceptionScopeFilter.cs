using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Application.Ports.Authorization;
using InviteMe.Domain.Weddings;
using InviteMe.Application.Ports.Authentication;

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
        var userId = services.GetRequiredService<ICurrentUser>().UserId!.Value;
        var access = await services.GetRequiredService<IWeddingAccessReader>().FindAsync(weddingId, userId, context.HttpContext.RequestAborted);
        if (access is null || !access.AllowsReception(receptionId))
            throw new ApplicationProblemException(ProblemKind.NotFound, "RECEPTION_NOT_FOUND", "Reception was not found.");
        var reception = await services.GetRequiredService<IReceptionManagementStore>().GetAsync(weddingId, receptionId, context.HttpContext.RequestAborted);
        if (reception is null) throw new ApplicationProblemException(ProblemKind.NotFound, "RECEPTION_NOT_FOUND", "Reception was not found.");
        if (reception.Status == WeddingReceptionStatus.DELETING)
            throw new ApplicationProblemException(ProblemKind.Conflict, "RECEPTION_DELETING", "Reception is being deleted.");
        if (reception.Status == WeddingReceptionStatus.FINALIZED)
        {
            var method = context.HttpContext.Request.Method;
            var isRead = HttpMethods.IsGet(method) || HttpMethods.IsHead(method);
            var isGiftReconciliation = context.HttpContext.Request.Path.Value?.Contains("/gifts", StringComparison.OrdinalIgnoreCase) == true;
            if (!isRead && !isGiftReconciliation)
                throw new ApplicationProblemException(ProblemKind.BusinessRule, "RECEPTION_FINALIZED", "Tiệc đã kết thúc; dữ liệu chỉ được xem.");
        }
        scope.Bind(weddingId, receptionId);
        if (access.ReceptionIds is not null) scope.RestrictCoHost();
        return await next(context);
    }
}
