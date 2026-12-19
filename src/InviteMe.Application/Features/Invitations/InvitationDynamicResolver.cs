using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using InviteMe.Domain.Weddings;

namespace InviteMe.Application.Features.Invitations;

public sealed record InvitationBindingContext(
    bool IsIllustrativeSample = false,
    string? SampleNotice = null,
    string? BrideName = null,
    string? GroomName = null,
    string? CoupleNames = null,
    Guid? ReceptionId = null,
    string? ReceptionName = null,
    string? InvitationTitle = null,
    DateTimeOffset? StartsAt = null,
    DateTimeOffset? WelcomeAt = null,
    string Timezone = "Asia/Ho_Chi_Minh",
    string? VenueName = null,
    string? VenueAddress = null,
    string? MapUrl = null,
    DateTimeOffset? RsvpDeadline = null,
    string? Honorific = null,
    string? RecipientName = null,
    string? RecipientLabel = null,
    string? WordingContent = null,
    string? RsvpUrl = null,
    IReadOnlyList<string>? MissingSetupFields = null);

public static class InvitationDynamicResolver
{
    public static InvitationBindingContext CreateIllustrativeSample(
        string? weddingTitle,
        string? websiteDraftJson)
    {
        var (groom, bride, couple) = ExtractCoupleNames(weddingTitle, websiteDraftJson, fallbackIllustrative: true);
        return new InvitationBindingContext(
            IsIllustrativeSample: true,
            SampleNotice: "Dữ liệu minh họa mẫu (chưa gắn với buổi tiệc thật)",
            BrideName: bride,
            GroomName: groom,
            CoupleNames: couple,
            ReceptionId: null,
            ReceptionName: "Tiệc cưới (Minh họa)",
            InvitationTitle: "Lễ Thành Hôn (Minh họa)",
            StartsAt: new DateTimeOffset(2027, 4, 18, 18, 0, 0, TimeSpan.FromHours(7)),
            WelcomeAt: new DateTimeOffset(2027, 4, 18, 17, 30, 0, TimeSpan.FromHours(7)),
            Timezone: "Asia/Ho_Chi_Minh",
            VenueName: "Trung tâm Hội nghị Minh Họa",
            VenueAddress: "123 Đường Hoa Hồng, Quận 1, TP. Hồ Chí Minh",
            MapUrl: null,
            RsvpDeadline: new DateTimeOffset(2027, 4, 10, 23, 59, 0, TimeSpan.FromHours(7)),
            Honorific: "Anh/Chị",
            RecipientName: "Quý khách",
            RecipientLabel: "anh/chị Quý khách",
            WordingContent: InvitationWording.Render(
                InvitationWording.Defaults(),
                new WordingRecipient(Guid.Empty, "Quý khách", "Anh/Chị")).Content,
            RsvpUrl: null,
            MissingSetupFields: []);
    }

    public static (string? GroomName, string? BrideName, string? CoupleNames) ExtractCoupleNames(
        string? weddingTitle,
        string? websiteJson,
        bool fallbackIllustrative = false)
    {
        string? groom = null;
        string? bride = null;
        string? couple = null;

        if (!string.IsNullOrWhiteSpace(websiteJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(websiteJson);
                var root = doc.RootElement;
                if (root.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Object)
                {
                    groom = ReadPersonName(content, "groom");
                    bride = ReadPersonName(content, "bride");
                }
                if (string.IsNullOrWhiteSpace(groom) && root.TryGetProperty("partnerOne", out var p1) && p1.ValueKind == JsonValueKind.String)
                    groom = Clean(p1.GetString());
                if (string.IsNullOrWhiteSpace(bride) && root.TryGetProperty("partnerTwo", out var p2) && p2.ValueKind == JsonValueKind.String)
                    bride = Clean(p2.GetString());
                if (string.IsNullOrWhiteSpace(groom) && string.IsNullOrWhiteSpace(bride) &&
                    root.TryGetProperty("nodes", out var nodes) && nodes.TryGetProperty("ROOT", out var frame) &&
                    frame.TryGetProperty("props", out var props) && props.TryGetProperty("cover", out var cover) &&
                    cover.TryGetProperty("names", out var names) && names.ValueKind == JsonValueKind.String)
                {
                    couple = Clean(names.GetString()?.Replace("\r", "").Replace("\n", " "));
                }
            }
            catch (JsonException)
            {
                // Ignore malformed website draft JSON and fall back cleanly.
            }
        }

        var cleanTitle = Clean(weddingTitle);
        if (string.IsNullOrWhiteSpace(groom) && string.IsNullOrWhiteSpace(bride) && !string.IsNullOrWhiteSpace(cleanTitle))
        {
            var parts = cleanTitle.Split('&', 2, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2)
            {
                groom = parts[0];
                bride = parts[1];
            }
        }

        if (!string.IsNullOrWhiteSpace(groom) && !string.IsNullOrWhiteSpace(bride))
            couple = $"{groom} & {bride}";
        else
            couple ??= !string.IsNullOrWhiteSpace(cleanTitle) ? cleanTitle : (groom ?? bride);

        if (fallbackIllustrative)
        {
            groom ??= "Minh";
            bride ??= "Lan";
            couple ??= $"{groom} & {bride}";
        }

        return (groom, bride, couple);
    }

    public static IReadOnlyList<string> GetMissingReceptionFields(WeddingReception? reception)
    {
        if (reception is null) return [];
        var missing = new List<string>();
        if (!reception.StartsAt.HasValue) missing.Add("startsAt");
        if (string.IsNullOrWhiteSpace(reception.VenueName)) missing.Add("venueName");
        if (string.IsNullOrWhiteSpace(reception.VenueAddress)) missing.Add("venueAddress");
        return missing;
    }

    public static JsonElement ResolveDocument(JsonElement document, InvitationBindingContext context)
    {
        var rootNode = JsonNode.Parse(document.GetRawText()) as JsonObject;
        if (rootNode is null || !rootNode.TryGetPropertyValue("nodes", out var nodesVal) || nodesVal is not JsonObject nodes)
            return document;

        var tz = ResolveTimeZone(context.Timezone);
        var widgetTimezone = string.Equals(context.Timezone, "UTC", StringComparison.OrdinalIgnoreCase)
            ? "UTC"
            : "Asia/Ho_Chi_Minh";

        if (nodes.TryGetPropertyValue("ROOT", out var rootFrameNode) && rootFrameNode is JsonObject rootFrame &&
            rootFrame.TryGetPropertyValue("props", out var rootPropsNode) && rootPropsNode is JsonObject rootProps &&
            rootProps.TryGetPropertyValue("cover", out var coverNode) && coverNode is JsonObject coverObj &&
            coverObj.TryGetPropertyValue("bindReceptionData", out var coverBind) && coverBind?.GetValue<bool>() == true)
        {
            if (!string.IsNullOrWhiteSpace(context.CoupleNames))
                coverObj["names"] = Truncate(context.CoupleNames, 150);
            coverObj["date"] = context.StartsAt.HasValue
                ? Truncate(FormatDate(context.StartsAt.Value, tz, "dd.MM.yyyy"), 100)
                : "";
        }

        foreach (var kv in nodes)
        {
            if (kv.Value is not JsonObject nodeObj) continue;
            var typeName = (nodeObj["type"] as JsonObject)?["resolvedName"]?.GetValue<string>();
            if (nodeObj["props"] is not JsonObject props) continue;

            if (typeName == "StudioText" &&
                props.TryGetPropertyValue("textBinding", out var bindingNode) &&
                bindingNode is not null)
            {
                var binding = bindingNode.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(binding) && binding != "invitationWording")
                {
                    var dateFormat = props.TryGetPropertyValue("dateFormat", out var fmtNode) && fmtNode is not null
                        ? fmtNode.GetValue<string>()
                        : null;
                    props["text"] = Truncate(ResolveTextBinding(binding, dateFormat, context, tz), 10000);
                }
            }
            else if (props.TryGetPropertyValue("bindReceptionData", out var bindNode) && bindNode?.GetValue<bool>() == true)
            {
                if (typeName is "StudioCalendar" or "StudioCountdown")
                {
                    if (context.StartsAt.HasValue)
                    {
                        var local = TimeZoneInfo.ConvertTime(context.StartsAt.Value, tz);
                        props["eventDate"] = local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                        if (typeName == "StudioCountdown")
                        {
                            props["eventTime"] = local.ToString("HH:mm", CultureInfo.InvariantCulture);
                            props["timezone"] = widgetTimezone;
                        }
                    }
                    else
                    {
                        props.Remove("eventDate");
                        if (typeName == "StudioCountdown") props.Remove("eventTime");
                    }
                }
                else if (typeName == "StudioMap")
                {
                    var combinedAddress = JoinNonEmpty(" · ", context.VenueName, context.VenueAddress);
                    props["address"] = Truncate(combinedAddress, 500);
                }
                else if (typeName == "StudioAction" &&
                         props.TryGetPropertyValue("action", out var actionNode) &&
                         actionNode?.GetValue<string>() == "calendar")
                {
                    if (context.StartsAt.HasValue)
                    {
                        var local = TimeZoneInfo.ConvertTime(context.StartsAt.Value, tz);
                        props["eventDate"] = local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                        props["eventTime"] = local.ToString("HH:mm", CultureInfo.InvariantCulture);
                        props["timezone"] = widgetTimezone;
                    }
                    var combinedAddress = JoinNonEmpty(", ", context.VenueName, context.VenueAddress);
                    if (!string.IsNullOrWhiteSpace(combinedAddress))
                        props["address"] = Truncate(combinedAddress, 500);
                    if (!string.IsNullOrWhiteSpace(context.InvitationTitle) &&
                        (!props.TryGetPropertyValue("message", out var msgNode) || string.IsNullOrWhiteSpace(msgNode?.GetValue<string>())))
                    {
                        props["message"] = Truncate(context.InvitationTitle, 2000);
                    }
                }
            }
        }

        return JsonSerializer.Deserialize<JsonElement>(rootNode.ToJsonString());
    }

    public static string ResolveTextBinding(
        string binding,
        string? dateFormat,
        InvitationBindingContext context,
        TimeZoneInfo? tz = null)
    {
        var zone = tz ?? ResolveTimeZone(context.Timezone);
        return binding switch
        {
            "invitationWording" => context.WordingContent ?? "",
            "wedding.brideName" => Clean(context.BrideName) ?? "",
            "wedding.groomName" => Clean(context.GroomName) ?? "",
            "wedding.coupleNames" => Clean(context.CoupleNames) ?? "",
            "reception.invitationTitle" => Clean(context.InvitationTitle) ?? Clean(context.ReceptionName) ?? "",
            "reception.date" => context.StartsAt.HasValue ? FormatDate(context.StartsAt.Value, zone, dateFormat) : "",
            "reception.welcomeTime" => context.WelcomeAt.HasValue ? FormatTime(context.WelcomeAt.Value, zone) : "",
            "reception.startTime" => context.StartsAt.HasValue ? FormatTime(context.StartsAt.Value, zone) : "",
            "reception.dateTime" => context.StartsAt.HasValue
                ? $"{FormatTime(context.StartsAt.Value, zone)} · {FormatDate(context.StartsAt.Value, zone, dateFormat)}"
                : "",
            "reception.timezone" => FormatTimezoneLabel(context.Timezone, zone),
            "reception.venueName" => Clean(context.VenueName) ?? "",
            "reception.venueAddress" => Clean(context.VenueAddress) ?? "",
            "reception.rsvpDeadline" => context.RsvpDeadline.HasValue ? FormatDate(context.RsvpDeadline.Value, zone, dateFormat) : "",
            "guest.honorific" => Clean(context.Honorific) ?? "",
            "guest.recipientName" => Clean(context.RecipientName) ?? "",
            "guest.recipientLabel" => Clean(context.RecipientLabel) ?? Clean(context.RecipientName) ?? "",
            "guest.rsvpUrl" => SafePublicUrl(context.RsvpUrl) ?? "",
            _ => ""
        };
    }

    public static TimeZoneInfo ResolveTimeZone(string? timezoneId)
    {
        if (!string.IsNullOrWhiteSpace(timezoneId))
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(timezoneId.Trim());
            }
            catch (TimeZoneNotFoundException) { }
            catch (InvalidTimeZoneException) { }
        }

        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById("Asia/Ho_Chi_Minh");
        }
        catch
        {
            return TimeZoneInfo.CreateCustomTimeZone("ICT", TimeSpan.FromHours(7), "Asia/Ho_Chi_Minh", "ICT");
        }
    }

    public static string FormatDate(DateTimeOffset timestamp, TimeZoneInfo tz, string? format)
    {
        var local = TimeZoneInfo.ConvertTime(timestamp, tz);
        return format switch
        {
            "dd.MM.yyyy" => local.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture),
            "long-vi" => $"Ngày {local:dd} tháng {local:MM} năm {local:yyyy}",
            "iso" => local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            _ => local.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)
        };
    }

    public static string FormatTime(DateTimeOffset timestamp, TimeZoneInfo tz)
    {
        var local = TimeZoneInfo.ConvertTime(timestamp, tz);
        return local.ToString("HH:mm", CultureInfo.InvariantCulture);
    }

    private static string FormatTimezoneLabel(string? rawId, TimeZoneInfo tz)
    {
        if (string.Equals(rawId, "UTC", StringComparison.OrdinalIgnoreCase) || tz.BaseUtcOffset == TimeSpan.Zero)
            return "UTC (GMT+0)";
        if (string.Equals(rawId, "Asia/Ho_Chi_Minh", StringComparison.OrdinalIgnoreCase) || tz.BaseUtcOffset == TimeSpan.FromHours(7))
            return "Giờ Việt Nam (GMT+7)";
        var sign = tz.BaseUtcOffset >= TimeSpan.Zero ? "+" : "-";
        var abs = tz.BaseUtcOffset.Duration();
        return abs.Minutes == 0 ? $"GMT{sign}{abs.Hours}" : $"GMT{sign}{abs.Hours}:{abs.Minutes:00}";
    }

    private static string? ReadPersonName(JsonElement content, string key)
    {
        if (!content.TryGetProperty(key, out var p) || p.ValueKind != JsonValueKind.Object) return null;
        if (p.TryGetProperty("displayName", out var d) && d.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(d.GetString()))
            return Clean(d.GetString());
        if (p.TryGetProperty("fullName", out var f) && f.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(f.GetString()))
            return Clean(f.GetString());
        return null;
    }

    private static string? SafePublicUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var trimmed = url.Trim();
        return Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed) &&
               parsed.Scheme is "https" or "http" &&
               string.IsNullOrEmpty(parsed.UserInfo)
            ? trimmed
            : null;
    }

    private static string JoinNonEmpty(string separator, params string?[] values) =>
        string.Join(separator, values.Select(Clean).Where(v => !string.IsNullOrWhiteSpace(v)));

    private static string? Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return string.Join(' ', value.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];
}
