using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Domain.Guests;

namespace InviteMe.UnitTests;
public sealed class PlanningImportCandidateTests
{
    private static readonly Guid Id = Guid.NewGuid();
    private static ImportGuestSnapshot Guest() => new(Id, null, "An", "Bác", 4, "BRIDE", GuestGroupKind.RELATIVES,
        "0901111111", "an@example.com", "Có trẻ nhỏ", Version: 3);
    [Fact] public void EveryExistingCandidateCanBeExplicitlySelectedEvenBeyondTen()
    {
        var guests = Enumerable.Range(0, 12).Select(_ => Guest() with { Id = Guid.NewGuid() }).ToArray();
        var check = PlanningImportChecks.Match([new(2, "An", Phone: "0988888888")], guests, includeAdvisoryMatches: true).Single();
        Assert.Equal(12, check.MatchCount); Assert.Equal(12, check.Matches.Count);
        Assert.All(check.Matches, x => { Assert.NotNull(x.Guest); Assert.Equal(3, x.Guest!.Version); });
    }
}
