using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Weddings.Website;
using InviteMe.Application.Ports.Authentication;
using InviteMe.Application.Ports.Authorization;
using InviteMe.Domain.Weddings;

namespace InviteMe.UnitTests;

public sealed class StoryWishHostTests
{
    [Fact]
    public async Task ListForWeddingAsync_AllowsOwnerAndGiftViewerAndDeniesUnauthorized()
    {
        var weddingId = Guid.NewGuid();
        var ownerId = Guid.NewGuid();
        var coHostId = Guid.NewGuid();
        var strangerId = Guid.NewGuid();
        var wishes = new[]
        {
            new StoryWishDto(Guid.NewGuid(), "Minh", "Chúc hai bạn trăm năm hạnh phúc!", DateTime.UtcNow, LikeCount: 4, CommentCount: 1)
        };
        var store = new StubWishStore(wishes);

        var ownerHandler = new StoryWishHandler(null!, store, new StubAccess(weddingId, ownerId, null), new StubUser(ownerId));
        var ownerResult = await ownerHandler.ListForWeddingAsync(weddingId, CancellationToken.None);
        Assert.Single(ownerResult);
        Assert.Equal("Minh", ownerResult[0].Name);

        var coHostHandler = new StoryWishHandler(null!, store, new StubAccess(weddingId, ownerId, [WeddingPermission.GIFT_VIEW]), new StubUser(coHostId));
        var coHostResult = await coHostHandler.ListForWeddingAsync(weddingId, CancellationToken.None);
        Assert.Single(coHostResult);

        var strangerHandler = new StoryWishHandler(null!, store, new StubAccess(weddingId, ownerId, []), new StubUser(strangerId));
        var ex = await Assert.ThrowsAsync<ApplicationProblemException>(() => strangerHandler.ListForWeddingAsync(weddingId, CancellationToken.None));
        Assert.Equal(ProblemKind.Forbidden, ex.Kind);
    }

    private sealed class StubUser(Guid id) : ICurrentUser
    {
        public Guid? UserId => id;
        public string? Email => "test@local";
        public bool IsAuthenticated => true;
    }

    private sealed class StubAccess(Guid weddingId, Guid ownerId, WeddingPermission[]? memberPermissions) : IWeddingAccessReader
    {
        public Task<WeddingAccess?> FindAsync(Guid id, Guid userId, CancellationToken ct)
        {
            if (id != weddingId) return Task.FromResult<WeddingAccess?>(null);
            if (userId == ownerId) return Task.FromResult<WeddingAccess?>(new WeddingAccess(ownerId, false, new HashSet<WeddingPermission>()));
            if (memberPermissions is null || memberPermissions.Length == 0) return Task.FromResult<WeddingAccess?>(null);
            return Task.FromResult<WeddingAccess?>(new WeddingAccess(ownerId, true, new HashSet<WeddingPermission>(memberPermissions)));
        }
    }

    private sealed class StubWishStore(IReadOnlyList<StoryWishDto> wishes) : IStoryWishStore
    {
        public Task<IReadOnlyList<StoryWishDto>> ListAsync(string slug, string? visitorKeyHash, CancellationToken ct) => Task.FromResult(wishes);
        public Task<IReadOnlyList<StoryWishDto>> ListForWeddingAsync(Guid weddingId, CancellationToken ct) => Task.FromResult(wishes);
        public Task<StoryWishDto> AddAsync(string slug, string name, string message, CancellationToken ct) => throw new NotImplementedException();
        public Task<StoryWishCommentPageDto?> ListCommentsAsync(string slug, Guid wishId, int skip, int take, CancellationToken ct) => throw new NotImplementedException();
        public Task<StoryWishCommentDto?> AddCommentAsync(string slug, Guid wishId, string name, string message, CancellationToken ct) => throw new NotImplementedException();
        public Task<bool> DeleteWishAsync(Guid weddingId, Guid wishId, Guid actorId, CancellationToken ct) => Task.FromResult(true);
        public Task<bool> DeleteCommentAsync(Guid weddingId, Guid wishId, Guid commentId, Guid actorId, CancellationToken ct) => Task.FromResult(true);
        public Task<StoryWishLikeDto?> SetLikedAsync(string slug, Guid wishId, string visitorKeyHash, bool liked, CancellationToken ct) => throw new NotImplementedException();
    }
}
