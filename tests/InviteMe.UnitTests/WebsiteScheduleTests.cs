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

    [Fact]
    public void ReceptionCanDriveCountdownAndIsFrozenIntoPublishedWebsite()
    {
        var receptionId = Guid.NewGuid();
        var start = DateTimeOffset.Parse("2027-12-12T18:30:00+07:00");
        var document = JsonNode.Parse("""
            {"pages":[{"sections":[
              {"type":"events","content":{"eventIds":[],"events":[]}},
              {"type":"countdown","content":{}}
            ]}]}
            """)!.AsObject();
        var receptionEventId = $"reception:{receptionId}";
        document["pages"]![0]!["sections"]![0]!["content"]!["eventIds"] = new JsonArray(receptionEventId);
        document["pages"]![0]!["sections"]![1]!["content"]!["targetEventId"] = receptionEventId;
        var receptionEvent = new WeddingEventDto($"reception:{receptionId}", "Tiệc nhà gái", null, start, null,
            "Asia/Ho_Chi_Minh", "Trung tâm tiệc cưới", "Quận 1", null, 101);

        StoryBuilderV4Contract.ResolveEventReferences(document, [receptionEvent]);

        var sections = document["pages"]![0]!["sections"]!;
        Assert.Equal("Tiệc nhà gái", sections[0]!["content"]!["events"]![0]!["title"]!.GetValue<string>());
        Assert.Equal(start.ToString("O"), sections[1]!["content"]!["targetDate"]!.GetValue<string>());
        Assert.Equal("Asia/Ho_Chi_Minh", sections[1]!["content"]!["timeZoneId"]!.GetValue<string>());

        StoryBuilderV4Contract.FreezeEventReferences(document);

        Assert.Null(sections[0]!["content"]!["eventIds"]);
        Assert.Null(sections[1]!["content"]!["targetEventId"]);
        Assert.Equal(start.ToString("O"), sections[1]!["content"]!["targetDate"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("2026-12-01T10:00:00+07:00")]
    public void ReceptionCountdownSurvivesDetachingLegacySetupBinding(string? legacyMainEventAt)
    {
        var receptionId = Guid.NewGuid();
        var receptionStart = DateTimeOffset.Parse("2027-12-12T18:30:00+07:00");
        var document = JsonNode.Parse("""
            {"schemaVersion":4,"pages":[{"sections":[{"type":"countdown","content":{"targetEventId":"manual","targetDate":"2025-01-01T00:00:00Z"},"bindings":[{"target":"countdown.targetDate","source":"wedding.mainEventAt","mode":"dynamic"}]}]}]}
            """)!.AsObject();
        document["pages"]![0]!["sections"]![0]!["content"]!["targetEventId"] = $"reception:{receptionId}";
        DateTimeOffset? mainEventAt = legacyMainEventAt is null ? null : DateTimeOffset.Parse(legacyMainEventAt);
        var receptionEvent = new WeddingEventDto($"reception:{receptionId}", "Tiệc chung", null, receptionStart, null,
            "Asia/Ho_Chi_Minh", null, null, null, 100, "JOINT");

        var setup = new WebsiteBindingData(null, mainEventAt, "Asia/Ho_Chi_Minh", null, null);
        StoryBuilderV4Contract.ResolveEventReferences(document, [receptionEvent]);
        StoryBuilderV4Contract.DetachSetupSchedule(document, setup);

        var countdown = document["pages"]![0]!["sections"]![0]!;
        Assert.Equal(receptionStart.ToString("O"), countdown["content"]!["targetDate"]!.GetValue<string>());
        Assert.Equal("manual", countdown["bindings"]![0]!["mode"]!.GetValue<string>());
    }
}
