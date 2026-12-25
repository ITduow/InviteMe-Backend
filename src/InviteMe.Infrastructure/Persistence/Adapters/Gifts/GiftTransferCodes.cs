using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Gifts;
using InviteMe.Domain.Gifts;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.Infrastructure.Persistence.Adapters.Gifts;

/// <summary>
/// Gives invitations their permanent MG transfer code. The caller holds the wedding lock and an open transaction; the
/// reservation lock stops any other writer from taking the same code before the caller commits.
/// </summary>
internal static class GiftTransferCodes
{
    public static async Task EnsureAsync(InviteMeDbContext db, IReadOnlyCollection<ReceptionInvitation> tracked, CancellationToken ct)
    {
        if (tracked.All(x => x.GiftTransferCode is not null)) return;
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({GiftStore.GiftCodeReservationLock})", ct);
        // Another request may have created a code since these rows were loaded; a printed code must never be replaced.
        var ids = tracked.Where(x => x.GiftTransferCode is null).Select(x => x.Id).ToArray();
        var current = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
            .Where(x => ids.Contains(x.Id) && x.GiftTransferCode != null).ToDictionaryAsync(x => x.Id, x => x.GiftTransferCode, ct);
        foreach (var row in tracked.Where(x => current.ContainsKey(x.Id))) row.GiftTransferCode = current[row.Id];

        for (var attempt = 0; attempt < 5; attempt++)
        {
            var missing = tracked.Where(x => x.GiftTransferCode is null).ToList();
            if (missing.Count == 0) return;
            var codes = new HashSet<string>(StringComparer.Ordinal);
            while (codes.Count < missing.Count) codes.Add(GiftRules.NewInvitationCode());
            var candidates = codes.ToArray();
            codes.ExceptWith(await db.Set<RetiredGiftReference>().AsNoTracking().Where(x => candidates.Contains(x.Code)).Select(x => x.Code).ToListAsync(ct));
            codes.ExceptWith(await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                .Where(x => x.GiftTransferCode != null && candidates.Contains(x.GiftTransferCode)).Select(x => x.GiftTransferCode!).ToListAsync(ct));
            foreach (var (row, code) in missing.Zip(codes)) row.GiftTransferCode = code;
        }
        if (tracked.Any(x => x.GiftTransferCode is null))
            throw new ApplicationProblemException(ProblemKind.BusinessRule, "GIFT_CODE_UNAVAILABLE", "Retry generating the transfer reference.");
    }
}
