using System.Globalization;
using System.Text;

namespace InviteMe.Application.Features.Invitations.PrintDesigns;

/// <summary>
/// Builds the VietQR (EMVCo / Napas 247) text for a transfer to a bank account, so the printed code is drawn by us as
/// vector squares instead of being downloaded as a small picture. No amount is included: guests decide it themselves.
/// </summary>
public static class VietQrPayload
{
    private const string NapasId = "A000000727";
    private const string TransferToAccount = "QRIBFTTA";

    public static string Build(string bankBin, string accountNumber, string? content = null)
    {
        if (bankBin is not { Length: 6 } || !bankBin.All(char.IsAsciiDigit))
            throw new ArgumentException("Bank BIN must contain 6 digits.", nameof(bankBin));
        if (string.IsNullOrWhiteSpace(accountNumber) || accountNumber.Length > 30 || !accountNumber.All(char.IsAsciiLetterOrDigit))
            throw new ArgumentException("Account number is invalid.", nameof(accountNumber));
        if (content is not null && (content.Length is 0 or > 25 || !content.All(char.IsAsciiLetterOrDigit)))
            throw new ArgumentException("Transfer content must contain 1-25 ASCII letters or digits.", nameof(content));

        var beneficiary = Field("00", bankBin) + Field("01", accountNumber);
        var merchant = Field("00", NapasId) + Field("01", beneficiary) + Field("02", TransferToAccount);
        var payload = new StringBuilder()
            .Append(Field("00", "01"))
            .Append(Field("01", "11")) // static: the same printed code can be scanned more than once
            .Append(Field("38", merchant))
            .Append(Field("53", "704"))
            .Append(Field("58", "VN"));
        if (content is not null) payload.Append(Field("62", Field("08", content)));
        payload.Append("6304");
        return payload.Append(Crc16(payload.ToString()).ToString("X4", CultureInfo.InvariantCulture)).ToString();
    }

    /// <summary>CRC-16/CCITT-FALSE, as required by EMVCo field 63.</summary>
    public static ushort Crc16(string text)
    {
        ushort crc = 0xFFFF;
        foreach (var value in Encoding.ASCII.GetBytes(text))
        {
            crc ^= (ushort)(value << 8);
            for (var bit = 0; bit < 8; bit++)
                crc = (ushort)((crc & 0x8000) != 0 ? (crc << 1) ^ 0x1021 : crc << 1);
        }
        return crc;
    }

    private static string Field(string id, string value) =>
        id + value.Length.ToString("00", CultureInfo.InvariantCulture) + value;
}
