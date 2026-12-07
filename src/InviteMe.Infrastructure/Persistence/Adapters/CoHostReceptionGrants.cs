using System.Text.Json;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Weddings.CoHosts;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.Infrastructure.Persistence.Adapters;

internal static class CoHostReceptionGrants
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static IReadOnlyList<CoHostGrant> Read(string? json) =>
        json is null ? [] : JsonSerializer.Deserialize<CoHostGrant[]>(json, Json) ?? [];

    public static async Task<string?> ValidateAndSerializeAsync(InviteMeDbContext db, Guid weddingId,
        IReadOnlyList<CoHostGrant> grants, CancellationToken ct)
    {
        var ids = grants.Select(g => g.ReceptionId).OfType<Guid>().Distinct().ToArray();
        if (ids.Length == 0) return null;

        if (await db.Set<WeddingReception>().CountAsync(r =>
            r.WeddingId == weddingId && ids.Contains(r.Id) && r.Status == WeddingReceptionStatus.ACTIVE, ct) != ids.Length)
            throw new ApplicationProblemException(ProblemKind.BadRequest, "COHOST_RECEPTION_NOT_FOUND",
                "Choose active receptions in this wedding.");

        return JsonSerializer.Serialize(grants, Json);
    }

    public static string? WithoutReception(string? json, Guid receptionId)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        var remaining = Read(json).Where(g => g.ReceptionId != receptionId).ToArray();
        return remaining.Length == 0 ? null : JsonSerializer.Serialize(remaining, Json);
    }
}
