namespace SafeLearnKids.Web.Services;

/// <summary>CSV cells for exports opened in spreadsheets. A value that a spreadsheet would read as a formula (=, +, -, @
/// at the start, also after spaces or line breaks, or a leading tab/line break) gets a leading quote mark (BUG-051).</summary>
public static class Csv
{
    public static string Cell(string? value)
    {
        value ??= "";
        var start = value.TrimStart(' ', '\t', '\r', '\n', '\u00A0');
        if (value.Length > 0 && ("\t\r\n".Contains(value[0]) || (start.Length > 0 && "=+-@".Contains(start[0])))) value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }
}
