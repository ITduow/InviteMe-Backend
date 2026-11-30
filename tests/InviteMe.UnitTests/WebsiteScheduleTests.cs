using System.Text.Json.Nodes;
using InviteMe.Application.Features.Weddings.Website;

namespace InviteMe.UnitTests;

public sealed class WebsiteScheduleTests
{
    [Fact]
    public void LegacyScheduleBecomesManualAndKeepsTheVisibleValues()
    {
        var document = JsonNode.Parse("""
            {"kind":"wedding-website","schemaVersion":4,"pages":[{"sections":[
              {"type":"countdown","content":{},"bindings":[{"target":"countdown.targetDate","source":"wedding.mainEventAt","mode":"dynamic"}]},
              {"type":"events","content":{"events":[{"id":"main","title":"Reception"}]},"bindings":[{"target":"mainEvent.venueName","source":"wedding.venueName","mode":"dynamic"}]}
            ]}]}
            """)!.AsObject();
        var date = DateTimeOffset.Parse("2027-06-18T10:00:00+07:00");
        StoryBuilderV4Contract.DetachSetupSchedule(document, new(null, date, "Asia/Ho_Chi_Minh", "Hall", "Address"));
        var sections = document["pages"]![0]!["sections"]!;
        Assert.NotNull(sections[0]!["content"]!["targetDate"]);
        Assert.Equal("manual", sections[0]!["bindings"]![0]!["mode"]!.GetValue<string>());
        Assert.Equal("Hall", sections[1]!["content"]!["events"]![0]!["venueName"]!.GetValue<string>());
        StoryBuilderV4Contract.ResolveBindings(document, new(null, date.AddDays(1), "Asia/Ho_Chi_Minh", "Other hall", null), "dynamic");
        Assert.Equal("Hall", sections[1]!["content"]!["events"]![0]!["venueName"]!.GetValue<string>());
    }

    [Fact]
    public void PublishedEventsKeepTheirResolvedContent()
    {
        var document = JsonNode.Parse("""
            {"pages":[{"sections":[{"type":"events","content":{"eventIds":["party"],"events":[{"id":"party","title":"Reception"}]}},{"type":"countdown","content":{"targetEventId":"party","targetDate":"2027-06-18T03:00:00Z"}}]}]}
            """)!.AsObject();
        StoryBuilderV4Contract.FreezeEventReferences(document);
        StoryBuilderV4Contract.ResolveEventReferences(document, []);
        var sections = document["pages"]![0]!["sections"]!;
        Assert.Null(sections[0]!["content"]!["eventIds"]);
        Assert.Equal("Reception", sections[0]!["content"]!["events"]![0]!["title"]!.GetValue<string>());
        Assert.NotNull(sections[1]!["content"]!["targetDate"]);
    }
}
