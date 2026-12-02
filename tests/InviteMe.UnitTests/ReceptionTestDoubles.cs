using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Billing;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Ports.Authentication;
using InviteMe.Application.Ports.Authorization;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Weddings;

namespace InviteMe.UnitTests;

internal sealed record TestUser(Guid? UserId) : ICurrentUser;

/// <summary>Grants exactly these permissions, for the whole wedding or (group set) for one guest group.</summary>
internal sealed class GrantedPermissions(IReadOnlyCollection<WeddingPermission> granted, PlanningGroupKind? group = null) : IWeddingPermissionService
{
    public Task RequireAsync(Guid weddingId, WeddingPermission permission, CancellationToken ct) => granted.Contains(permission)
        ? Task.CompletedTask
        : throw new ApplicationProblemException(ProblemKind.Forbidden, "WEDDING_ACCESS_DENIED", "Wedding permission is required.");
    public Task<bool> HasPermissionAsync(Guid weddingId, WeddingPermission permission, CancellationToken ct) => Task.FromResult(granted.Contains(permission));
    public async Task<WeddingPermissionScope> RequireScopeAsync(Guid weddingId, WeddingPermission permission, CancellationToken ct)
    {
        await RequireAsync(weddingId, permission, ct);
        return new(group is null, group is { } one ? new HashSet<PlanningGroupKind> { one } : new HashSet<PlanningGroupKind>());
    }
}

internal sealed class RecordingChanges : IPlanningChangePublisher
{
    public List<string> Types { get; } = [];
    public Task PublishAsync(Guid weddingId, PlanningChange change, CancellationToken ct) { Types.Add(change.Type); return Task.CompletedTask; }
}

/// <summary>A plan that includes everything except one feature.</summary>
internal sealed class DenyFeature(PlanFeature denied) : IWeddingEntitlements
{
    private readonly AllowAllEntitlements _rest = new();
    public Task<IReadOnlyList<PlanDto>> PlansAsync(CancellationToken ct) => _rest.PlansAsync(ct);
    public Task<WeddingPlanDto> GetAsync(Guid weddingId, CancellationToken ct) => _rest.GetAsync(weddingId, ct);
    public Task RequireQuotaAsync(Guid weddingId, PlanQuota quota, int adding, CancellationToken ct) => Task.CompletedTask;
    public Task RequireFeatureAsync(Guid weddingId, PlanFeature feature, CancellationToken ct) => feature == denied
        ? throw PlanRules.Limit(PlanRules.Name(feature), null, 0, 1, "BASIC", "Plan limit.") : Task.CompletedTask;
    public Task<PlanLimits> LimitsAsync(Guid weddingId, CancellationToken ct) => _rest.LimitsAsync(weddingId, ct);
    public Task<bool> BrandingBadgeForSlugAsync(string slug, CancellationToken ct) => _rest.BrandingBadgeForSlugAsync(slug, ct);
    public Task<bool> BrandingBadgeForGuestAsync(string invitationToken, CancellationToken ct) => _rest.BrandingBadgeForGuestAsync(invitationToken, ct);
    public Task<bool?> PublicLinkOpenAsync(string slug, CancellationToken ct) => _rest.PublicLinkOpenAsync(slug, ct);
}
