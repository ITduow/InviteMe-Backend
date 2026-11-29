using System.Security.Cryptography;
using System.Text;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.Infrastructure.Persistence.Adapters;

internal static class PublicTokenPersistence
{
    public static string Digest(string token) => RevokedInvitationToken.Digest(token);
    public static Task<bool> Retired(InviteMeDbContext db, string token, CancellationToken ct) =>
        db.Set<RevokedInvitationToken>().AnyAsync(t => t.TokenDigest == Digest(token), ct);
}
