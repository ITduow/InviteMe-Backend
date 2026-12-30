using FluentValidation;
using InviteMe.Application.Common.Behaviors;
using InviteMe.Application.Common.Models;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Ports.Authentication;
using InviteMe.Application.Ports.Authorization;
using InviteMe.Application.Ports.Rsvps;
using InviteMe.Domain.Weddings;

namespace InviteMe.Application.Features.Rsvps;

/// <summary>
/// RSVP use cases (Guest03 + Guest04 + Couple06 rules) on Guest Planning v2 parties. Public methods authenticate with the
/// planning guest's invitation token; host methods require wedding permissions (RSVP_VIEW to read, GUEST_EDIT to change).
/// After every saved change the wedding's realtime group is told to refetch (no personal data in the message).
/// </summary>
public sealed class RsvpHandler(IRsvpStore store, IWeddingPermissionService permissions, ICurrentUser user,
    RequestValidation<SubmitRsvp> validation, RequestValidation<PageRequest> pageValidation,
    RequestValidation<SaveRsvpSettings> settingsValidation, RequestValidation<LockRsvps> lockValidation,
    IPlanningChangePublisher changes)
{
    public Task<IReadOnlyList<CreatedRsvpMemberDto>> PublicCreateMembersAsync(string token, CreateRsvpMembers input, CancellationToken ct)
    {
        if (input.Members is null || input.Members.Count is < 1 or > 50
            || input.Members.Any(m => m is null || m.RequestId == Guid.Empty || string.IsNullOrWhiteSpace(m.FullName) || m.FullName.Trim().Length > 150)
            || input.Members.Select(m => m.RequestId).Distinct().Count() != input.Members.Count)
            throw new FluentValidation.ValidationException("Provide 1-50 members with distinct request IDs and names of 1-150 characters.");
        return store.PublicCreateMembersAsync(token, new(input.Members.Select(m => m with { FullName = m.FullName.Trim() }).ToArray()), ct);
    }
    public Task<RsvpMemberDto> PublicCreateMemberAsync(string token, CreateRsvpMember input, CancellationToken ct)
    {
        if (input.RequestId == Guid.Empty || string.IsNullOrWhiteSpace(input.FullName) || input.FullName.Trim().Length > 150)
            throw new FluentValidation.ValidationException("Provide a request ID and a name of 1-150 characters.");
        return store.PublicCreateMemberAsync(token, input with { FullName = input.FullName.Trim() }, ct);
    }
    public const string RsvpChanged = "RsvpChanged", RsvpRequested = "RsvpChangeRequested", RsvpLocksChanged = "RsvpLocksChanged",
        RsvpSettingsChanged = "RsvpSettingsChanged", SeatingNeedsAttention = "PlanningSeatingNeedsAttention",
        RsvpOverLimit = "RsvpOverLimit";

    public Task<RsvpDto> PublicGetAsync(string token, CancellationToken ct) => store.PublicGetAsync(token, ct);

    public async Task<RsvpWriteResult> PublicCreateAsync(string token, SubmitRsvp input, CancellationToken ct)
    { await ValidateGuestAsync(input, ct); return await Notify(await store.PublicSubmitAsync(token, input, RsvpWriteMode.Create, ct), ct); }

    public async Task<RsvpWriteResult> PublicReplaceAsync(string token, SubmitRsvp input, CancellationToken ct)
    { await ValidateGuestAsync(input, ct); return await Notify(await store.PublicSubmitAsync(token, input, RsvpWriteMode.Replace, ct), ct); }

    public Task<RsvpHubDto> PublicHubGetAsync(string token, CancellationToken ct, Guid? forGuestId = null) =>
        store.PublicHubGetAsync(token, ct, forGuestId);

    public async Task<RsvpWriteResult> PublicHubCreateAsync(string token, Guid receptionInvitationId, SubmitRsvp input, CancellationToken ct)
    { await ValidateGuestAsync(input, ct); return await Notify(await store.PublicHubSubmitAsync(token, receptionInvitationId, input, RsvpWriteMode.Create, ct), ct); }

    public async Task<RsvpWriteResult> PublicHubReplaceAsync(string token, Guid receptionInvitationId, SubmitRsvp input, CancellationToken ct)
    { await ValidateGuestAsync(input, ct); return await Notify(await store.PublicHubSubmitAsync(token, receptionInvitationId, input, RsvpWriteMode.Replace, ct), ct); }

    // The guest link is itself the source; only a host may state PHONE/CHAT/IN_PERSON/OTHER.
    private async Task ValidateGuestAsync(SubmitRsvp input, CancellationToken ct)
    {
        await validation.ValidateAsync(input, ct);
        if (input.Source is not null)
            throw new ValidationException([new FluentValidation.Results.ValidationFailure(nameof(SubmitRsvp.Source), "Source is set by hosts only.")]);
    }

    public async Task<RsvpDto> GetAsync(Guid weddingId, Guid guestId, CancellationToken ct)
    { await permissions.RequireGuestAsync(weddingId, WeddingPermission.RSVP_VIEW, guestId, ct); return await store.GetAsync(weddingId, guestId, ct); }

    public async Task<RsvpDto> SubmitAsync(Guid weddingId, Guid guestId, SubmitRsvp input, CancellationToken ct)
    {
        await permissions.RequireGuestAsync(weddingId, WeddingPermission.GUEST_EDIT, guestId, ct);
        await validation.ValidateAsync(input, ct);
        return (await Notify(await store.SubmitAsync(weddingId, guestId, user.UserId!.Value, input, ct), ct)).Rsvp;
    }

    /// <summary>"Đã xem": the couple has seen an over-threshold invitation and keeps its number of people. Needs GUEST_EDIT for that guest.</summary>
    public async Task<RsvpDto> AcknowledgeAsync(Guid weddingId, Guid guestId, CancellationToken ct)
    {
        await permissions.RequireGuestAsync(weddingId, WeddingPermission.GUEST_EDIT, guestId, ct);
        return (await Notify(await store.AcknowledgeAsync(weddingId, guestId, user.UserId!.Value, ct), ct)).Rsvp;
    }

    public async Task<PagedResult<RsvpRequestDto>> RequestsAsync(Guid weddingId, string? status, PageRequest page, CancellationToken ct)
    {
        await permissions.RequireWeddingWideAsync(weddingId, WeddingPermission.RSVP_VIEW, ct);
        await pageValidation.ValidateAsync(page, ct);
        var wanted = string.IsNullOrWhiteSpace(status) ? Domain.Rsvps.RsvpChangeRequest.Pending : status.Trim().ToUpperInvariant();
        if (wanted is not (Domain.Rsvps.RsvpChangeRequest.Pending or Domain.Rsvps.RsvpChangeRequest.Approved
            or Domain.Rsvps.RsvpChangeRequest.Rejected or Domain.Rsvps.RsvpChangeRequest.Superseded))
            throw new ValidationException([new FluentValidation.Results.ValidationFailure("status", "Status must be PENDING, APPROVED, REJECTED or SUPERSEDED.")]);
        return await store.RequestsAsync(weddingId, wanted, page, ct);
    }

    public async Task<RsvpDto> ResolveRequestAsync(Guid weddingId, Guid requestId, bool approve, CancellationToken ct)
    {
        await permissions.RequireWeddingWideAsync(weddingId, WeddingPermission.GUEST_EDIT, ct);
        return (await Notify(await store.ResolveRequestAsync(weddingId, requestId, user.UserId!.Value, approve, ct), ct)).Rsvp;
    }

    public async Task<LockRsvpsResult> LockAsync(Guid weddingId, LockRsvps input, CancellationToken ct)
    {
        await permissions.RequireWeddingWideAsync(weddingId, WeddingPermission.GUEST_EDIT, ct);
        await lockValidation.ValidateAsync(input, ct);
        var result = await store.LockAsync(weddingId, user.UserId!.Value, input, ct);
        await changes.PublishAsync(weddingId, new(RsvpLocksChanged, weddingId), ct);
        return result;
    }

    public async Task<RsvpSettingsDto> SettingsAsync(Guid weddingId, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(weddingId, WeddingPermission.RSVP_VIEW, ct) &&
            !await permissions.HasPermissionAsync(weddingId, WeddingPermission.WALK_IN_MANAGE, ct))
            await permissions.RequireWeddingWideAsync(weddingId, WeddingPermission.CHECKIN_MANAGE, ct);
        return await store.SettingsAsync(weddingId, ct);
    }

    public async Task<RsvpSettingsDto> SaveSettingsAsync(Guid weddingId, SaveRsvpSettings input, CancellationToken ct)
    {
        await permissions.RequireWeddingWideAsync(weddingId, WeddingPermission.GUEST_EDIT, ct);
        await settingsValidation.ValidateAsync(input, ct);
        var actor = user.UserId ?? throw new InviteMe.Application.Common.Errors.ApplicationProblemException(
            InviteMe.Application.Common.Errors.ProblemKind.Unauthenticated, "AUTHENTICATION_REQUIRED", "Authentication is required.");
        var result = await store.SaveSettingsAsync(weddingId, input, actor, ct);
        await changes.PublishAsync(weddingId, new(RsvpSettingsChanged, weddingId, result.Version), ct);
        return result;
    }

    // Called after commit; the publisher swallows delivery failures so a saved RSVP is never reported as failed.
    private async Task<RsvpWriteResult> Notify(RsvpWriteResult result, CancellationToken ct)
    {
        await changes.PublishAsync(result.WeddingId, new(result.Queued ? RsvpRequested : RsvpChanged, result.Rsvp.GuestId, result.Rsvp.Version), ct);
        if (result.OverLimit) // the guest has just answered with more people than the invitation's threshold
            await changes.PublishAsync(result.WeddingId, new(RsvpOverLimit, result.Rsvp.GuestId, result.Rsvp.Version), ct);
        if (result.SeatsNeedAttention)
            await changes.PublishAsync(result.WeddingId, new(SeatingNeedsAttention, result.WeddingId), ct);
        return result;
    }

}

/// <summary>
/// Change requests, locks, settings and reminders cover the whole guest list, so a co-host limited to some groups
/// (Couple04 scope) may not use them: 403 WEDDING_SCOPE_REQUIRED.
/// </summary>
internal static class RsvpPermissions
{
    public static async Task RequireWeddingWideAsync(this IWeddingPermissionService permissions, Guid weddingId, WeddingPermission permission,
        CancellationToken ct)
    {
        var scope = await permissions.RequireScopeAsync(weddingId, permission, ct);
        if (!scope.IsWeddingWide)
            throw new InviteMe.Application.Common.Errors.ApplicationProblemException(InviteMe.Application.Common.Errors.ProblemKind.Forbidden,
                "WEDDING_SCOPE_REQUIRED", "This operation requires wedding-wide permission.");
    }
}
