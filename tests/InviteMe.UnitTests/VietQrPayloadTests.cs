using InviteMe.Application.Features.Invitations.PrintDesigns;

namespace InviteMe.UnitTests;

public sealed class VietQrPayloadTests
{
    [Fact]
    public void ChecksumMatchesTheStandardCheckValue() => Assert.Equal(0x29B1, VietQrPayload.Crc16("123456789"));

    [Fact]
    public void PayloadCarriesBankAccountAndTransferCodeWithoutAnAmount()
    {
        var payload = VietQrPayload.Build("970422", "0900112233", "MG12345678");
        Assert.StartsWith("00020101021138540010A00000072701240006970422011009001122330208QRIBFTTA53037045802VN62140810MG123456786304", payload);
        Assert.Equal(VietQrPayload.Crc16(payload[..^4]).ToString("X4"), payload[^4..]);
        Assert.DoesNotContain("5802VN54", payload);
    }

    [Fact]
    public void ContentIsOptionalAndBadInputIsRefused()
    {
        Assert.DoesNotContain("6214", VietQrPayload.Build("970422", "0900112233"));
        Assert.Throws<ArgumentException>(() => VietQrPayload.Build("97042", "0900112233"));
        Assert.Throws<ArgumentException>(() => VietQrPayload.Build("970422", "09 00"));
        Assert.Throws<ArgumentException>(() => VietQrPayload.Build("970422", "0900", "mừng cưới"));
    }
}
