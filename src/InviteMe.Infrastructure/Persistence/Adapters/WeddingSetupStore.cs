using System.Text.Json;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Weddings.Setup;
using InviteMe.Domain.Audit;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace InviteMe.Infrastructure.Persistence.Adapters;

public sealed class WeddingSetupStore(InviteMeDbContext db, InviteMe.Application.Features.Billing.IWeddingEntitlements entitlements,
    IWeddingMediaStorage mediaStorage, IWeddingMediaCatalog mediaCatalog, IWeddingListReader listReader,
    TimeProvider? clock = null)
    : IWeddingSetupStore
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private static readonly JsonSerializerOptions AuditJson = new(JsonSerializerDefaults.Web);

    public async Task<WeddingWorkspaceResolutionDto> ResolveWorkspaceAsync(Guid userId, ResolveWorkspaceInput input, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var user = await db.Users.FromSqlInterpolated($"SELECT * FROM inviteme.users WHERE id={userId} FOR UPDATE")
            .SingleOrDefaultAsync(ct) ?? throw new ApplicationProblemException(ProblemKind.Unauthenticated, "AUTHENTICATION_REQUIRED", "Authentication is required.");
        if (user.Status != "ACTIVE")
            throw new ApplicationProblemException(ProblemKind.Forbidden, "ACCOUNT_INACTIVE", "Account is not active.");

        var page = await listReader.ListAsync(userId, new WeddingListQuery(1, 100, null, "createdAt"), ct);
        var workspaces = page.Items;
        var owned = workspaces.Where(w => w.IsOwner).ToArray();
        var coHost = workspaces.Where(w => !w.IsOwner).ToArray();

        if (workspaces.Count > 0)
        {
            await tx.CommitAsync(ct);
            if (input.PreferredWeddingId is { } preferredId &&
                workspaces.FirstOrDefault(w => w.Id == preferredId) is { } chosen)
            {
                return new(chosen, workspaces, Created: false, RequiresSelection: false);
            }
            if (owned.Length == 1)
                return new(owned[0], workspaces, Created: false, RequiresSelection: false);
            if (owned.Length > 1)
                return new(owned[0], workspaces, Created: false, RequiresSelection: true);
            // Co-host/staff with 0 owned weddings: never auto-create a Wedding!
            return new(coHost[0], workspaces, Created: false, RequiresSelection: coHost.Length > 1);
        }

        // Check if this account is currently in a co-host invite acceptance flow or has a pending co-host invite (staff-only onboarding).
        var normalizedEmail = user.Email?.Trim().ToUpperInvariant();
        var hasPendingCoHostInvite = !string.IsNullOrWhiteSpace(normalizedEmail) &&
            await db.Set<InviteMe.Domain.Weddings.CoHostInvitation>().AsNoTracking()
                .AnyAsync(inv => inv.NormalizedEmail == normalizedEmail &&
                                 (inv.Status == "PENDING" || inv.Status == "SENT") &&
                                 inv.ExpiresAt > DateTimeOffset.UtcNow, ct);
        if (input.CoHostInviteFlow || hasPendingCoHostInvite)
        {
            await tx.CommitAsync(ct);
            return new(null, [], Created: false, RequiresSelection: false);
        }

        // W0 new couple: initialize 1 draft Wedding, unpublished Settings, Free Subscription, 0 Receptions.
        string temporarySlug;
        do
        {
            temporarySlug = WeddingSlug.GenerateTemporary();
            await LockSlugsAsync([temporarySlug], ct);
        }
        while (await db.Weddings.AnyAsync(x => x.Slug.ToLower() == temporarySlug, ct) ||
               await SlugReleasedByAnotherWedding(temporarySlug, null, ct));

        var displayName = string.IsNullOrWhiteSpace(user.FullName) ? null : user.FullName.Trim();
        var title = string.IsNullOrWhiteSpace(displayName)
            ? "Không gian cưới của chúng mình"
            : $"Không gian cưới của {displayName}";
        if (title.Length > 200) title = title[..200].Trim();

        var wedding = Wedding.Create(userId, title, temporarySlug, null, null);
        var settings = WeddingSettings.Create(wedding.Id);
        db.Weddings.Add(wedding);
        db.WeddingSettings.Add(settings);
        var freePlanId = await db.Set<InviteMe.Domain.Billing.Plan>()
            .Where(x => x.Code == InviteMe.Domain.Billing.Plan.Free)
            .Select(x => x.Id).SingleAsync(ct);
        db.Add(InviteMe.Domain.Billing.Subscription.ForWedding(userId, freePlanId, wedding.Id, DateTimeOffset.UtcNow));
        db.AuditLogs.Add(AuditLog.ForWedding(wedding.Id, userId, "WEDDING_CREATED"));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        var refreshed = await listReader.ListAsync(userId, new WeddingListQuery(1, 100, null, "createdAt"), ct);
        var primary = refreshed.Items.FirstOrDefault(w => w.Id == wedding.Id) ?? refreshed.Items.FirstOrDefault();
        return new(primary, refreshed.Items, Created: true, RequiresSelection: false);
    }

    public async Task<WeddingSetupDto> CreateAsync(Guid ownerId, CreateWeddingInput input, string normalizedSlug, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        _ = await db.Users.FromSqlInterpolated($"SELECT * FROM inviteme.users WHERE id={ownerId} FOR UPDATE")
            .SingleOrDefaultAsync(ct) ?? throw new ApplicationProblemException(ProblemKind.Unauthenticated, "AUTHENTICATION_REQUIRED", "Authentication is required.");
        if (await db.Weddings.AnyAsync(x => x.OwnerUserId == ownerId && x.Status != "ARCHIVED", ct))
            throw new ApplicationProblemException(ProblemKind.Conflict, "WEDDING_ALREADY_EXISTS",
                "Tài khoản này đã có một không gian cưới đang hoạt động. Bạn chỉ có thể tạo mới sau khi xóa không gian cưới hiện tại.");

        await LockSlugsAsync([normalizedSlug], ct);
        if (await db.Weddings.AnyAsync(x => x.Slug.ToLower() == normalizedSlug, ct) || await SlugReleasedByAnotherWedding(normalizedSlug, null, ct))
            throw SlugConflict();

        var wedding = Wedding.Create(ownerId, input.Name!.Trim(), normalizedSlug, input.Capacity, NormalizeCover(input.CoverImageUrl));
        var settings = WeddingSettings.Create(wedding.Id);
        if (input.RsvpDeadline is { } deadline) settings.SetRsvpDeadline(deadline);
        if (input.EventDateTime is not null || input.VenueName is not null || input.VenueAddress is not null)
            settings.SetMainEvent(input.EventDateTime ?? settings.MainEventAt, input.VenueName ?? settings.VenueName, input.VenueAddress ?? settings.VenueAddress);
        var initialProfile = (input.Profile ?? new WeddingProfileDto()) with { SetupCompletedAt = _clock.GetUtcNow() };
        settings.SetSettingsJson(WeddingProfileJson.Write(settings.SettingsJson, initialProfile));
        db.Weddings.Add(wedding);
        db.WeddingSettings.Add(settings);
        // Every new wedding starts on the free plan; buying a plan replaces this row.
        var freePlanId = await db.Set<InviteMe.Domain.Billing.Plan>().Where(x => x.Code == InviteMe.Domain.Billing.Plan.Free)
            .Select(x => x.Id).SingleAsync(ct);
        db.Add(InviteMe.Domain.Billing.Subscription.ForWedding(ownerId, freePlanId, wedding.Id, _clock.GetUtcNow()));
        db.AuditLogs.Add(AuditLog.ForWedding(wedding.Id, ownerId, "WEDDING_CREATED"));

        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException ex) when (IsSlugConflict(ex)) { throw SlugConflict(); }
        await tx.CommitAsync(ct);
        return (await GetAsync(wedding.Id, ct))!;
    }

    public async Task<WeddingSetupDto?> GetAsync(Guid weddingId, CancellationToken ct)
    {
        var wedding = await db.Weddings.AsNoTracking().SingleOrDefaultAsync(x => x.Id == weddingId, ct);
        if (wedding is null) return null;
        var settings = await db.WeddingSettings.AsNoTracking().SingleOrDefaultAsync(x => x.WeddingId == weddingId, ct);
        var hasReception = await db.Set<WeddingReception>().AsNoTracking()
            .AnyAsync(x => x.WeddingId == weddingId && x.Status != WeddingReceptionStatus.DELETING, ct);
        var profile = WeddingProfileJson.Read(settings?.SettingsJson);
        var setupCompleted = WeddingProfileJson.IsSetupCompleted(
            wedding.Slug, profile, hasReception, !string.IsNullOrWhiteSpace(settings?.WebsiteDraftJson));
        var canEditSlugInitially = WeddingSlug.IsGeneratedTemporary(wedding.Slug) &&
            ReadSlugs(settings?.PreviousSlugsJson).Count == 0 &&
            (settings?.WebsiteStatus ?? WebsitePublicationStatus.DRAFT) != WebsitePublicationStatus.PUBLISHED;
        return new(wedding.Id, wedding.Title, wedding.Slug, settings?.MainEventAt, settings?.VenueName,
            settings?.VenueAddress, wedding.MaxCapacity, settings?.RsvpDeadline, wedding.CoverImageUrl,
            settings?.Timezone ?? "Asia/Ho_Chi_Minh", wedding.Status,
            wedding.Version, wedding.CreatedAt, wedding.UpdatedAt,
            setupCompleted, canEditSlugInitially, profile);
    }

    public async Task<WeddingSetupDto> UpdateAsync(Guid weddingId, UpdateWeddingInput input, string normalizedSlug, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var wedding = await db.Weddings.FromSqlInterpolated($"SELECT * FROM inviteme.weddings WHERE id={weddingId} FOR UPDATE")
            .SingleOrDefaultAsync(ct) ?? throw new ApplicationProblemException(ProblemKind.NotFound, "WEDDING_NOT_FOUND", "Wedding was not found.");
        if (!wedding.CanEdit)
            throw new ApplicationProblemException(ProblemKind.BusinessRule, "WEDDING_CLOSED", "Wedding setup cannot be changed in its current state.");
        if (wedding.Version != input.ExpectedVersion)
            throw new ApplicationProblemException(ProblemKind.Conflict, "WEDDING_CONCURRENCY_CONFLICT", "Wedding changed. Reload it before saving.");
        var oldSlug = wedding.Slug;
        var settings = await db.WeddingSettings.FromSqlInterpolated($"SELECT * FROM inviteme.wedding_settings WHERE wedding_id={weddingId} FOR UPDATE").SingleOrDefaultAsync(ct);
        if (settings is null) { settings = WeddingSettings.Create(weddingId); db.WeddingSettings.Add(settings); }
        var normalizedCover = NormalizeCover(input.CoverImageUrl);
        if (mediaStorage.TryGetOwnedFileName(weddingId, normalizedCover, out var coverFileName) &&
            !await mediaCatalog.ContainsAsync(weddingId, coverFileName, ct) &&
            !string.Equals(NormalizeCover(wedding.CoverImageUrl), normalizedCover, StringComparison.Ordinal))
        {
            await entitlements.RequireQuotaAsync(weddingId, InviteMe.Application.Features.Billing.PlanQuota.MediaImages, 1, ct);
        }
        if (!await WeddingMediaPersistenceGuard.CoverMediaExistsAsync(weddingId, normalizedCover, mediaStorage, mediaCatalog, ct))
            throw new ApplicationProblemException(ProblemKind.Conflict, "WEDDING_COVER_MEDIA_MISSING", "This cover image is no longer in the wedding media library. Choose another image.");
        await LockSlugsAsync([wedding.Slug.ToLowerInvariant(), normalizedSlug], ct);
        if (await db.Weddings.AnyAsync(x => x.Id != weddingId && x.Slug.ToLower() == normalizedSlug, ct)
            || await SlugReleasedByAnotherWedding(normalizedSlug, weddingId, ct)) throw SlugConflict();
        var effectiveEventDateTime = input.EventDateTime ?? settings.MainEventAt;
        var effectiveRsvpDeadline = input.RsvpDeadline ?? settings.RsvpDeadline;
        if (effectiveEventDateTime is { } eventDateTime && effectiveRsvpDeadline is { } rsvpDeadline && rsvpDeadline > eventDateTime)
            throw new ApplicationProblemException(ProblemKind.BadRequest, "RSVP_DEADLINE_AFTER_WEDDING",
                "RSVP deadline must not be after the wedding date.");
        if (!string.Equals(oldSlug, normalizedSlug, StringComparison.OrdinalIgnoreCase))
        {
            var history = ReadSlugs(settings.PreviousSlugsJson);
            var isFirstCompletionFromTemporary = WeddingSlug.IsGeneratedTemporary(oldSlug) &&
                history.Count == 0 && settings.WebsiteStatus != WebsitePublicationStatus.PUBLISHED;
            if (!isFirstCompletionFromTemporary)
            {
                await entitlements.RequireFeatureAsync(weddingId, InviteMe.Application.Features.Billing.PlanFeature.CustomSlug, ct);
                // Keep old public addresses inside the wedding settings document, so existing links continue to resolve.
                history.RemoveAll(x => x.Slug == normalizedSlug);
                if (!await SlugReleasedByAnotherWedding(oldSlug.ToLowerInvariant(), weddingId, ct))
                    history.Add(new(oldSlug.ToLowerInvariant(), DateTimeOffset.UtcNow));
                settings.SetPreviousSlugsJson(JsonSerializer.Serialize(history, AuditJson));
            }
        }
        var allocated = (await GuestCapacity.Allocations(db, weddingId, ct, weddingWide: true)).Values.Sum();
        if (input.Capacity is { } limit && limit < allocated)
            throw new ApplicationProblemException(ProblemKind.BusinessRule, "CAPACITY_BELOW_ALLOCATED",
                $"Không thể giảm sức chứa xuống {limit} vì hiện có {allocated} khách đã được thêm.");
        wedding.UpdateSetup(input.Name!.Trim(), normalizedSlug, input.Capacity ?? wedding.MaxCapacity, NormalizeCover(input.CoverImageUrl));
        if (input.EventDateTime is not null || input.VenueName is not null || input.VenueAddress is not null)
            settings.SetMainEvent(input.EventDateTime ?? settings.MainEventAt, input.VenueName ?? settings.VenueName, input.VenueAddress ?? settings.VenueAddress);
        if (input.RsvpDeadline is { } deadline) settings.SetRsvpDeadline(deadline);
        if (input.Profile is not null)
        {
            var existingProfile = WeddingProfileJson.Read(settings.SettingsJson);
            var mergedProfile = input.Profile with
            {
                SetupCompletedAt = existingProfile?.SetupCompletedAt ?? (!WeddingSlug.IsGeneratedTemporary(normalizedSlug) ? _clock.GetUtcNow() : null)
            };
            settings.SetSettingsJson(WeddingProfileJson.Write(settings.SettingsJson, mergedProfile));
        }

        var actorId = wedding.OwnerUserId;
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "weddings", weddingId, "WEDDING_UPDATED", actorId,
            metadata: JsonSerializer.Serialize(new { fields = new[] { "name", "eventDateTime", "venueName", "venueAddress", "capacity", "rsvpDeadline", "coverImageUrl", "slug", "profile" }, slugChanged = oldSlug != normalizedSlug }, AuditJson)));
        if (oldSlug != normalizedSlug)
            db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "weddings", weddingId, "WEDDING_SLUG_CHANGED", actorId,
                metadata: JsonSerializer.Serialize(new { oldSlug, newSlug = normalizedSlug }, AuditJson)));

        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException ex) when (IsSlugConflict(ex)) { throw SlugConflict(); }
        catch (DbUpdateConcurrencyException)
        {
            throw new ApplicationProblemException(ProblemKind.Conflict, "WEDDING_CONCURRENCY_CONFLICT", "Wedding changed. Reload it before saving.");
        }
        await tx.CommitAsync(ct);
        return (await GetAsync(weddingId, ct))!;
    }

    public async Task<WeddingSetupDto> CompleteSetupAsync(Guid weddingId, CompleteWeddingSetupInput input, string normalizedSlug, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var wedding = await db.Weddings.FromSqlInterpolated($"SELECT * FROM inviteme.weddings WHERE id={weddingId} FOR UPDATE")
            .SingleOrDefaultAsync(ct) ?? throw new ApplicationProblemException(ProblemKind.NotFound, "WEDDING_NOT_FOUND", "Wedding was not found.");
        if (!wedding.CanEdit)
            throw new ApplicationProblemException(ProblemKind.BusinessRule, "WEDDING_CLOSED", "Wedding setup cannot be changed in its current state.");
        if (wedding.Version != input.ExpectedVersion)
            throw new ApplicationProblemException(ProblemKind.Conflict, "WEDDING_CONCURRENCY_CONFLICT", "Wedding changed. Reload it before saving.");
        var oldSlug = wedding.Slug;
        var settings = await db.WeddingSettings.FromSqlInterpolated($"SELECT * FROM inviteme.wedding_settings WHERE wedding_id={weddingId} FOR UPDATE").SingleOrDefaultAsync(ct);
        if (settings is null) { settings = WeddingSettings.Create(weddingId); db.WeddingSettings.Add(settings); }

        var normalizedCover = input.CoverImageUrl is null ? NormalizeCover(wedding.CoverImageUrl) : NormalizeCover(input.CoverImageUrl);
        if (mediaStorage.TryGetOwnedFileName(weddingId, normalizedCover, out var coverFileName) &&
            !await mediaCatalog.ContainsAsync(weddingId, coverFileName, ct) &&
            !string.Equals(NormalizeCover(wedding.CoverImageUrl), normalizedCover, StringComparison.Ordinal))
        {
            await entitlements.RequireQuotaAsync(weddingId, InviteMe.Application.Features.Billing.PlanQuota.MediaImages, 1, ct);
        }
        if (!await WeddingMediaPersistenceGuard.CoverMediaExistsAsync(weddingId, normalizedCover, mediaStorage, mediaCatalog, ct))
            throw new ApplicationProblemException(ProblemKind.Conflict, "WEDDING_COVER_MEDIA_MISSING", "This cover image is no longer in the wedding media library. Choose another image.");

        await LockSlugsAsync([wedding.Slug.ToLowerInvariant(), normalizedSlug], ct);
        if (await db.Weddings.AnyAsync(x => x.Id != weddingId && x.Slug.ToLower() == normalizedSlug, ct)
            || await SlugReleasedByAnotherWedding(normalizedSlug, weddingId, ct)) throw SlugConflict();

        if (!string.Equals(oldSlug, normalizedSlug, StringComparison.OrdinalIgnoreCase))
        {
            var history = ReadSlugs(settings.PreviousSlugsJson);
            var isFirstCompletionFromTemporary = WeddingSlug.IsGeneratedTemporary(oldSlug) &&
                history.Count == 0 && settings.WebsiteStatus != WebsitePublicationStatus.PUBLISHED;
            if (!isFirstCompletionFromTemporary)
            {
                await entitlements.RequireFeatureAsync(weddingId, InviteMe.Application.Features.Billing.PlanFeature.CustomSlug, ct);
                history.RemoveAll(x => x.Slug == normalizedSlug);
                if (!await SlugReleasedByAnotherWedding(oldSlug.ToLowerInvariant(), weddingId, ct))
                    history.Add(new(oldSlug.ToLowerInvariant(), _clock.GetUtcNow()));
                settings.SetPreviousSlugsJson(JsonSerializer.Serialize(history, AuditJson));
            }
        }

        var now = _clock.GetUtcNow();
        wedding.UpdateSetup(input.Name.Trim(), normalizedSlug, wedding.MaxCapacity, normalizedCover);
        if (input.EventDateTime is not null)
            settings.SetMainEvent(input.EventDateTime, settings.VenueName, settings.VenueAddress);

        var existingProfile = WeddingProfileJson.Read(settings.SettingsJson);
        var profile = new WeddingProfileDto(
            input.GroomName,
            input.BrideName,
            input.WelcomeMessage,
            input.GroomParents,
            input.BrideParents,
            input.ContactPhone,
            existingProfile?.SetupCompletedAt ?? now);
        settings.SetSettingsJson(WeddingProfileJson.Write(settings.SettingsJson, profile));

        var actorId = wedding.OwnerUserId;
        var createdReceptionCount = 0;
        if (input.Receptions is { Count: > 0 } receptions)
        {
            await entitlements.RequireQuotaAsync(weddingId, InviteMe.Application.Features.Billing.PlanQuota.Receptions, receptions.Count, ct);
            var limits = await entitlements.LimitsAsync(weddingId, ct);
            var timezone = string.IsNullOrWhiteSpace(settings.Timezone) ? "Asia/Ho_Chi_Minh" : settings.Timezone;
            foreach (var recInput in receptions)
            {
                if (recInput.MaxCapacity is { } cap && limits.GuestPlaces is { } maxPlaces && cap > maxPlaces)
                    throw new ApplicationProblemException(ProblemKind.BusinessRule, "PLAN_LIMIT_REACHED",
                        $"Sức chứa {cap} vượt giới hạn {maxPlaces} khách của gói hiện tại.");
                var rec = WeddingReception.Create(weddingId, recInput.Name, now);
                rec.Configure(
                    recInput.StartsAt,
                    endsAt: null,
                    timezone: timezone,
                    venueName: recInput.VenueName,
                    venueAddress: recInput.VenueAddress,
                    deadline: null,
                    maxCapacity: recInput.MaxCapacity,
                    now: now,
                    defaultPartySlots: 1,
                    allowExtraSlotRequests: true,
                    name: recInput.Name,
                    welcomeAt: recInput.WelcomeAt,
                    updateWelcomeAt: recInput.WelcomeAt.HasValue);
                db.Add(rec);
                db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "wedding_receptions", rec.Id, "RECEPTION_CREATED", actorId));
                createdReceptionCount++;
            }
        }

        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "weddings", weddingId, "WEDDING_SETUP_COMPLETED", actorId,
            metadata: JsonSerializer.Serialize(new { slug = normalizedSlug, createdReceptionCount }, AuditJson)));
        if (oldSlug != normalizedSlug)
            db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "weddings", weddingId, "WEDDING_SLUG_CHANGED", actorId,
                metadata: JsonSerializer.Serialize(new { oldSlug, newSlug = normalizedSlug }, AuditJson)));

        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException ex) when (IsSlugConflict(ex)) { throw SlugConflict(); }
        catch (DbUpdateConcurrencyException)
        {
            throw new ApplicationProblemException(ProblemKind.Conflict, "WEDDING_CONCURRENCY_CONFLICT", "Wedding changed. Reload it before saving.");
        }
        await tx.CommitAsync(ct);
        return (await GetAsync(weddingId, ct))!;
    }

    private async Task<bool> SlugReleasedByAnotherWedding(string normalizedSlug, Guid? weddingId, CancellationToken ct)
    {
        var exists = weddingId is null
            ? await db.Database.SqlQuery<bool>($"""
                SELECT EXISTS (
                    SELECT 1 FROM inviteme.wedding_settings
                    WHERE previous_slugs_json @> jsonb_build_array(jsonb_build_object('slug', {normalizedSlug}))) AS "Value"
                """).SingleAsync(ct)
            : await db.Database.SqlQuery<bool>($"""
                SELECT EXISTS (
                    SELECT 1 FROM inviteme.wedding_settings
                    WHERE wedding_id <> {weddingId.Value}
                      AND previous_slugs_json @> jsonb_build_array(jsonb_build_object('slug', {normalizedSlug}))) AS "Value"
                """).SingleAsync(ct);
        return exists;
    }

    private async Task LockSlugsAsync(IEnumerable<string> slugs, CancellationToken ct)
    {
        foreach (var slug in slugs.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({slug}, 0))", ct);
    }

    public async Task<bool> SlugAvailableAsync(string normalizedSlug, Guid? exceptWeddingId, CancellationToken ct) =>
        !await SlugReleasedByAnotherWedding(normalizedSlug, exceptWeddingId, ct) &&
        !await db.Weddings.AsNoTracking().AnyAsync(x => x.Slug.ToLower() == normalizedSlug &&
            (exceptWeddingId == null || x.Id != exceptWeddingId.Value), ct);

    private static List<PreviousSlug> ReadSlugs(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<List<PreviousSlug>>(json, AuditJson) ?? []; }
        catch (JsonException) { return []; }
    }

    private sealed record PreviousSlug(string Slug, DateTimeOffset ChangedAt);

    public Task<WeddingCoverUpdateResult> SetCoverImageAsync(Guid weddingId, string imageUrl, int expectedVersion, Guid actorId, CancellationToken ct) =>
        UpdateCoverImageAsync(weddingId, imageUrl, expectedVersion, actorId, "WEDDING_COVER_IMAGE_UPDATED", ct);

    public Task<WeddingCoverUpdateResult> RemoveCoverImageAsync(Guid weddingId, int expectedVersion, Guid actorId, CancellationToken ct) =>
        UpdateCoverImageAsync(weddingId, null, expectedVersion, actorId, "WEDDING_COVER_IMAGE_REMOVED", ct);

    private async Task<WeddingCoverUpdateResult> UpdateCoverImageAsync(Guid weddingId, string? imageUrl, int expectedVersion,
        Guid actorId, string action, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var wedding = await db.Weddings.FromSqlInterpolated($"SELECT * FROM inviteme.weddings WHERE id={weddingId} FOR UPDATE")
            .SingleOrDefaultAsync(ct) ?? throw new ApplicationProblemException(ProblemKind.NotFound, "WEDDING_NOT_FOUND", "Wedding was not found.");
        if (!wedding.CanEdit)
            throw new ApplicationProblemException(ProblemKind.BusinessRule, "WEDDING_CLOSED", "Wedding setup cannot be changed in its current state.");
        if (wedding.Version != expectedVersion)
            throw new ApplicationProblemException(ProblemKind.Conflict, "WEDDING_CONCURRENCY_CONFLICT", "Wedding changed. Reload it before saving.");
        var settings = await db.WeddingSettings.FromSqlInterpolated($"SELECT * FROM inviteme.wedding_settings WHERE wedding_id={weddingId} FOR UPDATE").SingleOrDefaultAsync(ct);
        if (settings is null)
        {
            settings = WeddingSettings.Create(weddingId);
            db.WeddingSettings.Add(settings);
            await db.SaveChangesAsync(ct);
        }
        if (mediaStorage.TryGetOwnedFileName(weddingId, imageUrl, out var coverKey) &&
            !await mediaCatalog.ContainsAsync(weddingId, coverKey, ct) &&
            !string.Equals(NormalizeCover(wedding.CoverImageUrl), NormalizeCover(imageUrl), StringComparison.Ordinal))
        {
            await entitlements.RequireQuotaAsync(weddingId, InviteMe.Application.Features.Billing.PlanQuota.MediaImages, 1, ct);
        }
        if (!await WeddingMediaPersistenceGuard.CoverMediaExistsAsync(weddingId, imageUrl, mediaStorage, mediaCatalog, ct))
            throw new ApplicationProblemException(ProblemKind.Conflict, "WEDDING_COVER_MEDIA_MISSING", "This cover image is no longer in the wedding media library. Choose another image.");

        var previous = wedding.CoverImageUrl;
        wedding.UpdateCoverImage(imageUrl);
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "weddings", weddingId, action, actorId,
            metadata: JsonSerializer.Serialize(new { version = expectedVersion + 1 }, AuditJson)));
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException)
        {
            throw new ApplicationProblemException(ProblemKind.Conflict, "WEDDING_CONCURRENCY_CONFLICT", "Wedding changed. Reload it before saving.");
        }
        await tx.CommitAsync(ct);
        return new(previous, wedding.Version);
    }

    private static string? NormalizeCover(string? url) => string.IsNullOrWhiteSpace(url) ? null : url.Trim();

    private static bool IsSlugConflict(DbUpdateException exception) =>
        exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } postgres &&
        postgres.ConstraintName is "weddings_slug_key" or "uq_weddings_slug_lower" or "uq_wedding_slug_history_lower";

    private static ApplicationProblemException SlugConflict() => new(ProblemKind.Conflict,
        "WEDDING_SLUG_ALREADY_EXISTS", "This wedding URL is already in use. Please choose another slug.");
}
