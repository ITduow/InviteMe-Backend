namespace InviteMe.Domain.Common;

public static class DemoMarkers
{
    public const string Rsvp = "[DEMO_RSVP_V1]";
    public const string DietaryNote = "Ăn chay (dữ liệu demo)";
    public const string Gift = "[DEMO_GIFT_V1]";
    public const string CheckIn = "[DEMO_CHECKIN_V1]";

    public static bool IsDemoGift(string? message) => message is Gift or Rsvp;
}
