using FluentValidation;
using InviteMe.Application.Common.Behaviors;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Ports.Authentication;
using InviteMe.Application.Ports.Weddings;
using InviteMe.Domain.Weddings;

namespace InviteMe.Application.Features.Weddings.CoHosts;

public sealed record CoHostDto(
    Guid Id,
    Guid UserId,
    string Email,
    string FullName,
    string Status,
    IReadOnlyList<string> Permissions,
    DateTimeOffset? JoinedAt,
    DateTimeOffset CreatedAt,
    IReadOnlyList<CoHostPermissionScopeDto>? Scopes = null);

public sealed record CoHostPermissionScopeDto(string Permission, bool WeddingWide, IReadOnlyList<InviteMe.Domain.Guests.PlanningGroupKind> GroupIds, Guid? ReceptionId = null);

public sealed record UpdateCoHostScopesInput(IReadOnlyList<CoHostPermissionScopeInput> Grants);

internal static class CoHostPermissionCodes
{
    private static readonly HashSet<WeddingPermission> Assignable = [WeddingPermission.GUEST_VIEW, WeddingPermission.GUEST_EDIT,
        WeddingPermission.RSVP_VIEW, WeddingPermission.SEATING_VIEW, WeddingPermission.SEATING_EDIT, WeddingPermission.CHECKIN_MANAGE,
        WeddingPermission.GIFT_RECORD, WeddingPermission.WALK_IN_MANAGE];
    private static readonly IReadOnlyDictionary<string, WeddingPermission> Known =
        Enum.GetValues<WeddingPermission>().ToDictionary(x => x.ToString(), StringComparer.Ordinal);

    public static bool TryParse(string? code, out WeddingPermission permission)
    {
        permission = default;
        return code is not null && Known.TryGetValue(code, out permission);
    }

    public static bool IsKnown(string? code) => TryParse(code, out _);
    public static bool IsAssignable(string? code) => TryParse(code, out var permission) && Assignable.Contains(permission);

    public static bool ValidScopes(IReadOnlyList<CoHostPermissionScopeInput> grants) =>
        grants.All(g => g is not null && g.ReceptionId != Guid.Empty) &&
        grants.Select(g => g.ReceptionId.HasValue).Distinct().Count() <= 1 &&
        grants.Select(g => (g.ReceptionId, g.Permission)).Distinct().Count() == grants.Count;

    public static bool HasNoDuplicates(IReadOnlyList<string>? codes) =>
        codes is null || codes.Distinct(StringComparer.OrdinalIgnoreCase).Count() == codes.Count;
}

public sealed class UpdateCoHostScopesInputValidator : AbstractValidator<UpdateCoHostScopesInput>
{
    public UpdateCoHostScopesInputValidator()
    {
        RuleFor(x => x.Grants).NotNull();
        RuleForEach(x => x.Grants).NotNull().ChildRules(g =>
        {
            g.RuleFor(x => x.Permission).Must(CoHostPermissionCodes.IsAssignable);
            g.RuleFor(x => x.GroupIds).NotNull().Must(x => x is not null && x.Distinct().Count() == x.Count && x.All(Enum.IsDefined));
            g.RuleFor(x => x).Must(x => x.GroupIds is not null && (x.WeddingWide ? x.GroupIds.Count == 0 : x.GroupIds.Count > 0));
            g.RuleFor(x => x).Must(x => x.Permission is not (nameof(WeddingPermission.CHECKIN_MANAGE) or nameof(WeddingPermission.GIFT_RECORD) or nameof(WeddingPermission.WALK_IN_MANAGE)) ||
                                        (x.WeddingWide && x.GroupIds is { Count: 0 }))
                .WithMessage("CHECKIN_MANAGE, WALK_IN_MANAGE and GIFT_RECORD must be granted for the whole wedding, without guest-group scope.");
        });
        RuleFor(x => x.Grants).Must(x => x is null || CoHostPermissionCodes.ValidScopes(x));
    }
}

public sealed class CoHostHandler(
    ICoHostStore store,
    ICurrentUser current,
    RequestValidation<UpdateCoHostScopesInput> scopesValidation)
{
    public async Task<IReadOnlyList<CoHostDto>> ListAsync(Guid weddingId, CancellationToken ct)
    {
        var callerId = RequireCallerId();
        await EnsureOwnerAsync(weddingId, callerId, ct);
        return await store.ListAsync(weddingId, ct);
    }

    public async Task<CoHostDto> GetByIdAsync(Guid weddingId, Guid coHostUserId, CancellationToken ct)
    {
        var callerId = RequireCallerId();
        await EnsureOwnerAsync(weddingId, callerId, ct);
        return await store.GetByIdAsync(weddingId, coHostUserId, ct)
            ?? throw new ApplicationProblemException(ProblemKind.NotFound, "COHOST_NOT_FOUND", "Co-host not found.");
    }

    public async Task<CoHostDto> UpdateScopesAsync(Guid weddingId, Guid coHostUserId, UpdateCoHostScopesInput input, CancellationToken ct)
    {
        var callerId = RequireCallerId();
        await EnsureOwnerAsync(weddingId, callerId, ct);
        await scopesValidation.ValidateAsync(input, ct);
        return await store.UpdateScopesAsync(weddingId, coHostUserId, input.Grants.Select(x =>
            new CoHostGrant(Enum.Parse<WeddingPermission>(x.Permission), x.WeddingWide, x.GroupIds, x.ReceptionId)).ToArray(), callerId, ct);
    }

    public async Task RevokeAsync(Guid weddingId, Guid coHostUserId, CancellationToken ct)
    {
        var callerId = RequireCallerId();
        await EnsureOwnerAsync(weddingId, callerId, ct);
        await store.RevokeAsync(weddingId, coHostUserId, callerId, ct);
    }

    private Guid RequireCallerId() =>
        current.UserId ?? throw new ApplicationProblemException(ProblemKind.Unauthenticated, "AUTHENTICATION_REQUIRED", "Sign in first.");

    private async Task<Guid> EnsureOwnerAsync(Guid weddingId, Guid callerId, CancellationToken ct)
    {
        var ownerId = await store.GetWeddingOwnerIdAsync(weddingId, ct);
        if (ownerId != callerId)
            throw new ApplicationProblemException(ProblemKind.Forbidden, "OWNER_ONLY", "Only the wedding owner can manage co-hosts.");

        return callerId;
    }
}
