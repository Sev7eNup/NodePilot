using System.Text;

namespace NodePilot.Core.Security;

/// <summary>
/// Provider-neutral SQL identifier lexer shared by the API and external-agent adapters. It is not a
/// validating SQL parser; it exposes only conservative security predicates, ignores comments and
/// string literals, and keeps quoted identifiers.
/// </summary>
public static class SqlStatementInspector
{
    private const string UnicodeEscapedIdentifierMarker = "<unicode-escaped-identifier>";
    private const string EscapeStringLiteralMarker = "<escape-string-literal>";

    private static readonly HashSet<string> UnicodeEscapedIdentifierMarkers =
        new([UnicodeEscapedIdentifierMarker], StringComparer.Ordinal);
    private static readonly HashSet<string> EscapeStringLiteralMarkers =
        new([EscapeStringLiteralMarker], StringComparer.Ordinal);

    private static readonly HashSet<string> DynamicDataExporters = new(StringComparer.OrdinalIgnoreCase)
    {
        // PostgreSQL functions that take a table/query/schema/database name (often as a string)
        // and return its data or schema. The source cannot be determined outside that string,
        // so these are never safe on generic read-SQL surfaces.
        "query_to_xml", "table_to_xml", "cursor_to_xml", "schema_to_xml", "database_to_xml",
        "query_to_xmlschema", "table_to_xmlschema", "schema_to_xmlschema", "database_to_xmlschema",
        "query_to_xml_and_xmlschema", "table_to_xml_and_xmlschema",
        "schema_to_xml_and_xmlschema", "database_to_xml_and_xmlschema",
    };

    public static string? FindFirstIdentifier(
        string sql,
        IReadOnlySet<string> identifiers,
        bool includeQuoted = true, string? provider = null)
    {
        foreach (var token in Tokenize(sql, provider: provider))
        {
            if ((includeQuoted || !token.Quoted) && identifiers.Contains(token.Value))
                return token.Value;
        }

        return null;
    }

    public static bool ReferencesAnyIdentifier(string sql, IReadOnlySet<string> identifiers, string? provider = null)
        => FindFirstIdentifier(sql, identifiers, provider: provider) is not null;

    public static string? FindDynamicDataExporter(string sql, string? provider = null)
        => FindFirstIdentifier(sql, DynamicDataExporters, provider: provider);

    /// <summary>
    /// PostgreSQL's U&amp;"..." identifier form can encode any protected name. Agent-facing
    /// lexical policies reject the form instead of duplicating provider unescaping rules.
    /// </summary>
    public static bool ContainsUnicodeEscapedIdentifier(string sql, string? provider = null)
        => ReferencesAnyIdentifier(sql, UnicodeEscapedIdentifierMarkers, provider);

    /// <summary>PostgreSQL E-strings use backslash escaping, outside this lexer's literal grammar.</summary>
    public static bool ContainsEscapeStringLiteral(string sql, string? provider = null)
        => ReferencesAnyIdentifier(sql, EscapeStringLiteralMarkers, provider);

    /// <summary>
    /// True when <paramref name="second"/> follows <paramref name="first"/> as consecutive
    /// unquoted identifier tokens. Punctuation and comments are ignored, matching normal SQL
    /// keyword-pair parsing. A quoted identifier breaks the chain.
    /// </summary>
    public static bool ReferencesIdentifierPair(string sql, string first, string second, string? provider = null)
    {
        string? previous = null;
        foreach (var token in Tokenize(sql, provider: provider))
        {
            if (previous is not null
                && !token.Quoted
                && previous.Equals(first, StringComparison.OrdinalIgnoreCase)
                && token.Value.Equals(second, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            previous = token.Quoted ? null : token.Value;
        }

        return false;
    }

    /// <summary>
    /// Finds implicit column expansion, including expansions inside CTEs/derived tables and
    /// UNION branches. Positional aliases erase the original result names, so name-based
    /// secret masking cannot make these projections safe. COUNT(*) and multiplication do
    /// not expand columns. This is a conservative lexer predicate, not a SQL sandbox.
    /// </summary>
    public static bool ContainsImplicitColumnProjection(string sql, string? provider = null)
    {
        var tokens = Tokenize(sql, includeSyntax: true, provider).ToArray();
        for (var i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];
            if (token.Quoted) continue;
            // PostgreSQL's TABLE relation shorthand is equivalent to SELECT *.
            if (token.Value.Equals("TABLE", StringComparison.OrdinalIgnoreCase)) return true;
            if (token.Value != "*") continue;
            if (i >= 2 && i + 1 < tokens.Length
                && tokens[i - 1].Value == "(" && tokens[i + 1].Value == ")"
                && !tokens[i - 2].Quoted
                && tokens[i - 2].Value.Equals("COUNT", StringComparison.OrdinalIgnoreCase)) continue;
            // A multiplication operator has scalar operands on both sides. In particular,
            // SELECT [TOP n] *, alias.* and function(*) cannot meet this condition.
            if (i == 0 || i + 1 == tokens.Length
                || !CanEndScalar(tokens[i - 1]) || !CanStartScalar(tokens[i + 1])) return true;
        }
        return false;
    }

    public static string? FirstKeyword(string sql, string? provider = null)
    {
        if (string.IsNullOrWhiteSpace(sql)) return null;
        var first = Tokenize(sql, includeSyntax: true, provider).FirstOrDefault();
        return !first.Quoted && first.Value is { Length: > 0 } word && (char.IsLetter(word[0]) || word[0] == '_')
            ? word : null;
    }

    public static int CountStatements(string sql, string? provider = null)
    {
        if (string.IsNullOrWhiteSpace(sql)) return 0;
        var count = 0;
        var atStart = true;
        foreach (var token in Tokenize(sql, includeSyntax: true, provider))
        {
            if (!token.Quoted && token.Value == ";") atStart = true;
            else if (atStart)
            {
                count++;
                atStart = false;
            }
        }
        return count;
    }

    private static readonly HashSet<string> NonScalarKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "DISTINCT", "ALL", "TOP", "FROM", "WHERE", "AS", "INTO", "JOIN",
        "ON", "GROUP", "ORDER", "BY", "HAVING", "LIMIT", "OFFSET", "FETCH", "UNION",
        "INTERSECT", "EXCEPT", "RETURNING", "WHEN", "THEN", "ELSE", "AND", "OR",
    };

    private static bool IsScalarToken(SqlIdentifier token)
        => token.Quoted || (token.Value.Length > 0
            && (char.IsLetterOrDigit(token.Value[0]) || token.Value[0] is '_' or '#' or '@' or '$')
            && !NonScalarKeywords.Contains(token.Value));

    private static bool CanEndScalar(SqlIdentifier token) => token.Value == ")" || IsScalarToken(token);
    private static bool CanStartScalar(SqlIdentifier token) => token.Value is "(" or "+" or "-" || IsScalarToken(token);

    private static IEnumerable<SqlIdentifier> Tokenize(string sql, bool includeSyntax = false, string? provider = null)
    {
        for (var i = 0; i < sql.Length;)
        {
            if (char.IsWhiteSpace(sql[i]))
            {
                i++;
                continue;
            }

            if (i + 1 < sql.Length && sql[i] == '-' && sql[i + 1] == '-')
            {
                i += 2;
                while (i < sql.Length && sql[i] != '\n' && (sql[i] != '\r' || provider == "sqlite")) i++;
                continue;
            }

            if (i + 1 < sql.Length && sql[i] == '/' && sql[i + 1] == '*')
            {
                i += 2;
                var depth = 1;
                while (i < sql.Length && depth > 0)
                {
                    if (provider != "sqlite" && i + 1 < sql.Length && sql[i] == '/' && sql[i + 1] == '*')
                    {
                        depth++;
                        i += 2;
                    }
                    else if (i + 1 < sql.Length && sql[i] == '*' && sql[i + 1] == '/')
                    {
                        depth--;
                        i += 2;
                    }
                    else i++;
                }
                continue;
            }

            if (sql[i] is 'E' or 'e' && i + 1 < sql.Length && sql[i + 1] == '\'')
            {
                yield return new SqlIdentifier(EscapeStringLiteralMarker, Quoted: false);
                if (!includeSyntax) yield break; // Read-mode callers reject this marker before execution.
                i += 2;
                while (i < sql.Length)
                {
                    if (sql[i] == '\\' && i + 1 < sql.Length) { i += 2; continue; }
                    if (sql[i++] != '\'') continue;
                    if (i == sql.Length || sql[i] != '\'') break;
                    i++;
                }
                continue;
            }

            if (sql[i] == '\'')
            {
                SkipQuotedLiteral(sql, ref i, '\'');
                if (includeSyntax) yield return new SqlIdentifier("<value>", Quoted: true);
                continue;
            }

            if (sql[i] == ':' && i + 1 < sql.Length && sql[i + 1] == ':')
            {
                i += 2;
                yield return new SqlIdentifier("::", Quoted: false);
                continue;
            }

            if (sql[i] == '$' && provider is (null or "postgres") && TryReadDollarQuoteTag(sql, i, out var tag))
            {
                i += tag.Length;
                var end = sql.IndexOf(tag, i, StringComparison.Ordinal);
                i = end < 0 ? sql.Length : end + tag.Length;
                if (includeSyntax) yield return new SqlIdentifier("<value>", Quoted: true);
                continue;
            }

            if ((sql[i] == 'U' || sql[i] == 'u')
                && i + 2 < sql.Length
                && sql[i + 1] == '&'
                && sql[i + 2] == '"')
            {
                i += 3;
                _ = ReadEscapedIdentifier(sql, ref i, '"');
                yield return new SqlIdentifier(UnicodeEscapedIdentifierMarker, Quoted: false);
                continue;
            }

            if (sql[i] == '"' || (sql[i] == '`' && provider is (null or "sqlite")))
            {
                var quote = sql[i++];
                var value = ReadEscapedIdentifier(sql, ref i, quote);
                if (value.Length > 0) yield return new SqlIdentifier(value, Quoted: true);
                continue;
            }

            if (sql[i] == '[' && provider != "postgres")
            {
                i++;
                var value = ReadBracketIdentifier(sql, ref i, allowDoubledBracket: provider != "sqlite");
                if (value.Length > 0) yield return new SqlIdentifier(value, Quoted: true);
                continue;
            }

            if (char.IsLetter(sql[i]) || sql[i] == '_' || (sql[i] == '#' && provider != "postgres"))
            {
                var start = i++;
                while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] is '_' or '$' || (sql[i] == '#' && provider != "postgres"))) i++;
                yield return new SqlIdentifier(sql[start..i], Quoted: false);
                continue;
            }

            if (includeSyntax) yield return new SqlIdentifier(sql[i].ToString(), Quoted: false);
            i++;
        }
    }

    private static void SkipQuotedLiteral(string sql, ref int i, char quote)
    {
        i++;
        while (i < sql.Length)
        {
            if (sql[i] != quote) { i++; continue; }
            if (i + 1 < sql.Length && sql[i + 1] == quote) { i += 2; continue; }
            i++;
            return;
        }
    }

    private static string ReadEscapedIdentifier(string sql, ref int i, char quote)
    {
        var value = new StringBuilder();
        while (i < sql.Length)
        {
            if (sql[i] != quote) { value.Append(sql[i++]); continue; }
            if (i + 1 < sql.Length && sql[i + 1] == quote)
            {
                value.Append(quote);
                i += 2;
                continue;
            }
            i++;
            break;
        }
        return value.ToString();
    }

    private static string ReadBracketIdentifier(string sql, ref int i, bool allowDoubledBracket)
    {
        var value = new StringBuilder();
        while (i < sql.Length)
        {
            if (sql[i] != ']') { value.Append(sql[i++]); continue; }
            if (allowDoubledBracket && i + 1 < sql.Length && sql[i + 1] == ']')
            {
                value.Append(']');
                i += 2;
                continue;
            }
            i++;
            break;
        }
        return value.ToString();
    }

    private static bool TryReadDollarQuoteTag(string sql, int start, out string tag)
    {
        tag = string.Empty;
        var end = start + 1;
        if (end < sql.Length && char.IsDigit(sql[end])) return false;
        while (end < sql.Length && (char.IsLetterOrDigit(sql[end]) || sql[end] == '_')) end++;
        if (end >= sql.Length || sql[end] != '$') return false;
        tag = sql[start..(end + 1)];
        return true;
    }

    private readonly record struct SqlIdentifier(string Value, bool Quoted);
}
