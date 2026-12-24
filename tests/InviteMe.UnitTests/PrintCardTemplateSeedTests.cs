using System.Text.Json;
using InviteMe.Application.Features.Invitations.PrintDesigns;
using InviteMe.Infrastructure.Persistence;

namespace InviteMe.UnitTests;

public sealed class PrintCardTemplateSeedTests
{
    [Fact]
    public void EveryShippedTemplateCanBePrintedInEverySize()
    {
        using var stream = typeof(InviteMeDbContext).Assembly.GetManifestResourceStream("InviteMe.PrintCardTemplateSeed.json")!;
        using var seed = JsonDocument.Parse(stream);
        var templates = seed.RootElement.EnumerateArray().ToList();
        Assert.Equal(4, templates.Count);
        foreach (var template in templates)
        {
            var layouts = template.GetProperty("layouts").EnumerateArray().Select(layout =>
            {
                Assert.True(PrintCardDocument.TryParse(layout, out var document), template.GetProperty("slug").GetString());
                return document!;
            }).ToList();
            Assert.Equal(PrintCardFormat.All.Select(f => (f.CardType, f.Size)), layouts.Select(l => (l.CardType, l.Size)));
            Assert.All(layouts, layout => Assert.Empty(layout.BlockingIssues()));
            Assert.All(layouts.SelectMany(l => l.MediaSources), source => Assert.StartsWith("/images/template-studio/collection/print-", source));
        }
    }
}
