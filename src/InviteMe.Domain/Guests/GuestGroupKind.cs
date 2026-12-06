using System.Text.Json.Serialization;

namespace InviteMe.Domain.Guests;

[JsonConverter(typeof(JsonStringEnumConverter<GuestGroupKind>))]
public enum GuestGroupKind
{
    RELATIVES,
    FRIENDS,
    COLLEAGUES,
    PARTNERS,
    NEIGHBORS,
    OTHER,
    FAMILY,
    VIP
}

public static class GuestGroupKindNames
{
    public static string Vietnamese(this GuestGroupKind group) => group switch
    {
        GuestGroupKind.FAMILY => "Gia đình",
        GuestGroupKind.VIP => "Khách quan trọng",
        GuestGroupKind.RELATIVES => "Họ hàng",
        GuestGroupKind.FRIENDS => "Bạn bè",
        GuestGroupKind.COLLEAGUES => "Đồng nghiệp",
        GuestGroupKind.PARTNERS => "Đối tác",
        GuestGroupKind.NEIGHBORS => "Hàng xóm",
        _ => "Khác"
    };
}
