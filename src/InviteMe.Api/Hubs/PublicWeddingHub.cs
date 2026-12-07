using InviteMe.Domain.Guests;
using InviteMe.Domain.Weddings;
using InviteMe.Infrastructure.Persistence;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.Api.Hubs;

public sealed class PublicWeddingHub(InviteMeDbContext db, ReceptionRealtimeRegistry? registry = null) : Hub
{
    public static string WebsiteGroup(Guid id) => $"public-website:{id:D}";
    public static string InvitationGroup(Guid id, Guid? receptionId = null) => receptionId.HasValue ? $"public-invitation:{id:D}:reception:{receptionId:D}" : $"public-invitation:{id:D}";
    public async Task JoinWebsite(string slug)
    {
        if (string.IsNullOrEmpty(slug) || slug.Length is < 3 or > 80 ||
            slug.Any(c => !char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c != '-'))
            throw new HubException("WEBSITE_SLUG_INVALID");
        var id = await db.Weddings.AsNoTracking().Where(x => x.Slug == slug).Select(x => (Guid?)x.Id).SingleOrDefaultAsync(Context.ConnectionAborted);
        if (id is null) throw new HubException("WEBSITE_UNAVAILABLE");
        await Join(WebsiteGroup(id.Value));
    }
    public async Task JoinInvitation(string token)
    {
        if (string.IsNullOrEmpty(token) || token.Length != 64 || token.Any(c => !char.IsAsciiHexDigitLower(c)))
            throw new HubException("INVITATION_UNAVAILABLE");
        if (await db.Set<RevokedInvitationToken>().AnyAsync(t => t.TokenDigest == RevokedInvitationToken.Digest(token), Context.ConnectionAborted)) throw new HubException("INVITATION_UNAVAILABLE");
        // Subscribe even before first publication, so an already-open guest page can receive it.
        var id = await (from guest in db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
            join wedding in db.Weddings on guest.WeddingId equals wedding.Id
            join owner in db.Users on wedding.OwnerUserId equals owner.Id
            where guest.InvitationToken == token && guest.ArchivedAt == null && owner.Status == "ACTIVE" && (wedding.Status == "DRAFT" || wedding.Status == "PUBLISHED")
            select new { wedding.Id, ReceptionId = EF.Property<Guid?>(guest, "ReceptionId") }).SingleOrDefaultAsync(Context.ConnectionAborted);
        if (id is null)
        {
            var partyWeddingId = await (from party in db.Set<Party>().AsNoTracking()
                join wedding in db.Weddings on party.WeddingId equals wedding.Id
                join owner in db.Users on wedding.OwnerUserId equals owner.Id
                where party.InvitationToken == token && party.ArchivedAt == null && owner.Status == "ACTIVE" && (wedding.Status == "DRAFT" || wedding.Status == "PUBLISHED")
                select (Guid?)wedding.Id).SingleOrDefaultAsync(Context.ConnectionAborted);
            if (partyWeddingId is null) throw new HubException("INVITATION_UNAVAILABLE");
            await Join(InvitationGroup(partyWeddingId.Value, null));
            return;
        }
        if (id.ReceptionId is { } rid && (db.ReceptionContext is not { Enabled: true } || !await db.Set<WeddingReception>().AnyAsync(r => r.Id == rid && r.WeddingId == id.Id && r.Status == WeddingReceptionStatus.ACTIVE, Context.ConnectionAborted)))
            throw new HubException("INVITATION_UNAVAILABLE");
        await Join(InvitationGroup(id.Id, id.ReceptionId));
    }
    private async Task Join(string group)
    {
        if (Context.Items.TryGetValue("subscription", out var previous) && previous is string old && old != group)
            throw new HubException("ONE_SUBSCRIPTION_PER_CONNECTION");
        if (registry?.Join(group, Context.ConnectionId) == false) throw new HubException("INVITATION_UNAVAILABLE");
        await Groups.AddToGroupAsync(Context.ConnectionId, group, Context.ConnectionAborted);
        if (registry?.IsClosed(group) == true)
        {
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, group, Context.ConnectionAborted);
            throw new HubException("INVITATION_UNAVAILABLE");
        }
        Context.Items["subscription"] = group;
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    { registry?.Forget(Context.ConnectionId); return base.OnDisconnectedAsync(exception); }

}
