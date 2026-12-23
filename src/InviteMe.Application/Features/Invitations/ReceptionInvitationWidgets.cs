using System.Globalization;
using System.Text.Json.Nodes;
using InviteMe.Domain.Weddings;

namespace InviteMe.Application.Features.Invitations;

public static class ReceptionInvitationWidgets
{
    public static string? Location(string? name, string? address)
    {
        var parts = new[] { name?.Trim(), address?.Trim() }
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        var text = string.Join(" · ", parts);
        return text.Length == 0 ? null : text[..Math.Min(500, text.Length)];
    }

    public static string? SeedDocument(string? json, WeddingReception reception) =>
        Rewrite(json, false, reception.StartsAt, reception.Timezone,
            Location(reception.VenueName, reception.VenueAddress), reception.StartsAt.HasValue,
            !string.IsNullOrWhiteSpace(reception.VenueName) || !string.IsNullOrWhiteSpace(reception.VenueAddress)).Json ?? json;

    public static string? SeedSnapshot(string? json, WeddingReception reception) =>
        Rewrite(json, true, reception.StartsAt, reception.Timezone,
            Location(reception.VenueName, reception.VenueAddress), reception.StartsAt.HasValue,
            !string.IsNullOrWhiteSpace(reception.VenueName) || !string.IsNullOrWhiteSpace(reception.VenueAddress)).Json ?? json;

    public sealed record WidgetChange(string Field, string Label, string? Before, string? After);

    public static (string? Json, IReadOnlyList<WidgetChange> Changes) Rewrite(
        string? json, bool snapshot, DateTimeOffset? startsAt, string? timezone, string? location,
        bool updateCalendar, bool updateMap)
    {
        var changes = new List<WidgetChange>();
        if (string.IsNullOrWhiteSpace(json) || (!updateCalendar && !updateMap)) return (null, changes);
        var root = JsonNode.Parse(json) as JsonObject;
        var doc = snapshot ? root?["document"] as JsonObject : root;
        if (doc?["nodes"] is not JsonObject nodes) return (null, changes);

        var zone = InvitationDynamicResolver.ResolveTimeZone(timezone);
        var local = startsAt.HasValue ? TimeZoneInfo.ConvertTime(startsAt.Value, zone) : (DateTimeOffset?)null;
        var date = local?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var time = local?.ToString("HH:mm", CultureInfo.InvariantCulture);

        foreach (var node in nodes.Select(item => item.Value).OfType<JsonObject>())
        {
            if (node["props"] is not JsonObject props) continue;
            var type = node["type"]?["resolvedName"]?.GetValue<string>();
            if (type == "StudioCalendar" && updateCalendar)
            {
                var previousDate = props["eventDate"]?.GetValue<string>();
                var previousTime = props["eventTime"]?.GetValue<string>();
                if (previousDate == date && previousTime == time) continue;
                changes.Add(new("startsAt", "Ngày giờ trên widget Lịch", CalendarLabel(previousDate, previousTime), CalendarLabel(date, time)));
                Set(props, "eventDate", date);
                Set(props, "eventTime", time);
            }
            if (type == "StudioMap" && updateMap)
            {
                var previous = props["address"]?.GetValue<string>();
                if (string.Equals(previous, location, StringComparison.Ordinal)) continue;
                changes.Add(new("location", "Địa điểm trên widget Bản đồ", previous, location));
                props["address"] = location ?? "";
            }
        }

        return (changes.Count > 0 ? root?.ToJsonString() : null, changes);
    }

    private static string? CalendarLabel(string? date, string? time)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", out var parsed)) return null;
        var formatted = parsed.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
        return string.IsNullOrWhiteSpace(time) ? formatted : $"{time} · {formatted}";
    }

    private static void Set(JsonObject props, string key, string? value)
    {
        if (value is null) props.Remove(key);
        else props[key] = value;
    }
}
