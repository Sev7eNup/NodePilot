using System.Text;

namespace NodePilot.Api.Export;

/// <summary>
/// CSV escaping shared by every controller that streams a table export (audit log, support
/// events). Kept in one place so the two exports cannot drift into different quoting rules —
/// a consumer that parses both would otherwise see the same value escaped two ways.
/// </summary>
public static class CsvWriter
{
    /// <summary>
    /// RFC 4180 escaping plus spreadsheet formula protection for human-facing exports.
    /// Formula-like cells get a leading tab inside quotes; the tab remains part of the CSV value.
    /// NULL and empty render as empty (no quotes).
    /// </summary>
    public static void Field(StringBuilder sb, string? value)
    {
        if (string.IsNullOrEmpty(value)) return;
        // Spreadsheet clients may ignore leading whitespace/control characters before a formula.
        // Quote the whole field and put a tab before the original value so Excel treats it as text.
        var formulaLike = IsFormulaLike(value);
        var needsQuoting = formulaLike || value.IndexOfAny([',', '"', '\n', '\r']) >= 0;
        if (!needsQuoting) { sb.Append(value); return; }
        sb.Append('"');
        if (formulaLike) sb.Append('\t');
        foreach (var c in value)
        {
            if (c == '"') sb.Append("\"\"");
            else sb.Append(c);
        }
        sb.Append('"');
    }

    private static bool IsFormulaLike(string value)
    {
        var i = 0;
        while (i < value.Length && (char.IsWhiteSpace(value[i]) || char.IsControl(value[i])
                                    || value[i] is '\u200B' or '\u200C' or '\u200D' or '\u2060' or '\uFEFF')) i++;
        return i < value.Length && value[i] is '=' or '+' or '-' or '@'
            or '\uFF1D' or '\uFF0B' or '\uFF0D' or '\uFF20';
    }
}
