using System.Text.Json;
using InviteMe.Application.Features.AI;
using InviteMe.Application.Features.Invitations;
using InviteMe.Domain.AI;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Invitations;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.Infrastructure.Persistence.Adapters;

internal static class ThankYouVoicePersistence
{
    // The wording saved for the guest's own reception wins, then the wedding's, then the built-in table.
    public static async Task<IReadOnlyDictionary<Guid, ThankYouVoice>> LoadAsync(InviteMeDbContext db, Guid weddingId,
        IReadOnlyCollection<Guid> guestIds, CancellationToken ct)
    {
        var guests = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.WeddingId == weddingId && guestIds.Contains(x.Id))
            .Select(x => new
            {
                x.Id,
                ReceptionId = EF.Property<Guid?>(x, "ReceptionId"),
                x.Party!.RecipientName,
                Honorific = x.Party.Honorific != null && x.Party.Honorific != ""
                    ? x.Party.Honorific
                    : x.Party.Members
                        .Where(m => m.ArchivedAt == null && m.Honorific != null && m.Honorific != "")
                        .OrderBy(m => m.InvitationOrder).ThenBy(m => m.Id)
                        .Select(m => m.Honorific)
                        .FirstOrDefault()
            })
            .ToListAsync(ct);
        var presets = await PresetsAsync(db, weddingId, ct);
        return guests.ToDictionary(x => x.Id, x => ThankYouVoices.For(presets(x.ReceptionId), x.RecipientName, x.Honorific));
    }

    public static async Task<Func<Guid?, IReadOnlyList<WordingPreset>>> PresetsAsync(InviteMeDbContext db, Guid weddingId, CancellationToken ct)
    {
        var byReception = await db.Set<ReceptionInvitationDesign>().IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.WeddingId == weddingId && x.WordingPresetsJson != null)
            .Select(x => new { x.ReceptionId, x.WordingPresetsJson }).ToListAsync(ct);
        var weddingJson = await db.Set<InvitationWordingSettings>().AsNoTracking()
            .Where(x => x.WeddingId == weddingId).Select(x => x.PresetsJson).SingleOrDefaultAsync(ct);
        var wedding = Presets(weddingJson) ?? InvitationWording.Defaults();
        var receptions = byReception.ToDictionary(x => x.ReceptionId, x => Presets(x.WordingPresetsJson) ?? wedding);
        return receptionId => receptionId is { } id && receptions.TryGetValue(id, out var own) ? own : wedding;
    }

    private static IReadOnlyList<WordingPreset>? Presets(string? json)
    {
        if (json is null) return null;
        var presets = JsonSerializer.Deserialize<WordingPreset[]>(json);
        return InvitationWording.ConfigurationError(presets) is null ? presets : null;
    }
}
