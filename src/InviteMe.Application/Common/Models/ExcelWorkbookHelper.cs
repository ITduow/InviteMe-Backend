using ClosedXML.Excel;

namespace InviteMe.Application.Common.Models;

public static class ExcelWorkbookHelper
{
    public static TimeZoneInfo ResolveTimeZone(string? timezoneId)
    {
        if (!string.IsNullOrWhiteSpace(timezoneId))
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(timezoneId); }
            catch (TimeZoneNotFoundException) { }
            catch (InvalidTimeZoneException) { }
        }
        try { return TimeZoneInfo.FindSystemTimeZoneById("Asia/Ho_Chi_Minh"); }
        catch { return TimeZoneInfo.Utc; }
    }

    public static string SafeText(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        return value[0] is '=' or '+' or '-' or '@' or '\t' or '\r' ? "'" + value : value;
    }

    public static string FormatDateTime(DateTimeOffset? value, TimeZoneInfo tz) =>
        value is { } dt ? TimeZoneInfo.ConvertTime(dt, tz).ToString("dd/MM/yyyy HH:mm") : "";

    public static void SetText(IXLCell cell, string? value) => cell.Value = SafeText(value);

    public static void SetMoney(IXLCell cell, long? value)
    {
        if (value is { } amount)
        {
            cell.Value = amount;
            cell.Style.NumberFormat.Format = "#,##0";
        }
        else
        {
            cell.Value = "";
        }
    }

    public static void SetInt(IXLCell cell, int? value)
    {
        if (value is { } count)
        {
            cell.Value = count;
            cell.Style.NumberFormat.Format = "#,##0";
        }
        else
        {
            cell.Value = "";
        }
    }

    public static int WriteTitle(IXLWorksheet ws, string title, string? subtitle, int colSpan)
    {
        ws.Cell(1, 1).Value = SafeText(title);
        ws.Range(1, 1, 1, colSpan).Merge().Style
            .Font.SetBold(true)
            .Font.SetFontSize(14);
        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            ws.Cell(2, 1).Value = SafeText(subtitle);
            ws.Range(2, 1, 2, colSpan).Merge().Style
                .Font.SetFontSize(10)
                .Font.SetFontColor(XLColor.FromHtml("#555555"));
            return 4;
        }
        return 3;
    }

    public static void WriteHeader(IXLWorksheet ws, int row, IReadOnlyList<string> headers)
    {
        for (var i = 0; i < headers.Count; i++)
            ws.Cell(row, i + 1).Value = headers[i];
        var range = ws.Range(row, 1, row, headers.Count);
        range.Style.Font.SetBold(true);
        range.Style.Fill.SetBackgroundColor(XLColor.FromHtml("#F3E8EA"));
        range.Style.Border.BottomBorder = XLBorderStyleValues.Thin;
        range.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
    }

    public static void FinalizeSheet(IXLWorksheet ws, int headerRow, int lastRow, int lastCol, bool autoFilter = true)
    {
        ws.SheetView.FreezeRows(headerRow);
        if (autoFilter && lastRow >= headerRow)
            ws.Range(headerRow, 1, lastRow, lastCol).SetAutoFilter();
        ws.Columns(1, lastCol).AdjustToContents(12, 48);
    }

    public static byte[] ToBytes(XLWorkbook workbook)
    {
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }
}
