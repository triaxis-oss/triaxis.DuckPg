using System.Text;

namespace triaxis.DuckPg;

/// Minimal SQL text utilities: enough to find top-level keywords and identifiers without a parser.
/// DuckDB's json_serialize_sql() only handles SELECT, so DML rewriting has to do its own scanning.
static class SqlText
{
    /// A T-SQL variable's name as a DuckDB parameter. T-SQL lets one start with a digit, which DuckDB
    /// would read as a numbered parameter; prefixing every name that does not start with a letter
    /// keeps two names from ever becoming one.
    public static string Parameter(string name) => char.IsAsciiLetter(name[0]) ? name : "_" + name;

    /// PostgreSQL's `$1` written as DuckDB's named `$p1`. A numbered parameter must be bound by the
    /// number it was written with, and DuckDB counts only the ones a statement actually mentions --
    /// so `$3` on its own is "parameter number 3" in a statement that "only has 1", and no value can
    /// reach it by any spelling. A rewritten DML statement is several steps and none of them has to
    /// use every parameter, which makes that unreachable case the ordinary one. A name is not counted
    /// that way: DuckDB ignores one it was handed and does not want, so every step can take the same
    /// arguments. It is also what the TDS door has always sent, `@p0` rendering as `$p0`.
    public static string Rename(string sql)
    {
        StringBuilder? renamed = null;
        var copied = 0;
        for (var i = 0; i < sql.Length;)
        {
            var skip = SkipNonCode(sql, i);
            if (skip >= 0) { i = skip; continue; }

            if (sql[i] == '$' && i + 1 < sql.Length && char.IsAsciiDigit(sql[i + 1]) && IsBoundary(sql, i - 1))
            {
                renamed ??= new StringBuilder(sql.Length + 8);
                renamed.Append(sql, copied, i + 1 - copied).Append('p');
                copied = i + 1;
                for (i += 2; i < sql.Length && char.IsAsciiDigit(sql[i]); i++) { }
                continue;
            }
            i++;
        }
        return renamed is null ? sql : renamed.Append(sql, copied, sql.Length - copied).ToString();
    }

    public static IEnumerable<string> SplitStatements(string sql)
    {
        var start = 0;
        foreach (var i in TopLevel(sql, ';'))
        {
            var piece = sql[start..i];
            if (!string.IsNullOrWhiteSpace(piece)) yield return piece.Trim();
            start = i + 1;
        }
        var tail = sql[start..];
        if (!string.IsNullOrWhiteSpace(tail)) yield return tail.Trim();
    }

    public static List<string> SplitList(string sql, char separator)
    {
        var parts = new List<string>();
        var start = 0;
        foreach (var i in TopLevel(sql, separator))
        {
            parts.Add(sql[start..i].Trim());
            start = i + 1;
        }
        parts.Add(sql[start..].Trim());
        return parts;
    }

    public static int FindKeyword(string sql, string keyword, int from = 0)
    {
        var depth = 0;
        for (var i = from; i < sql.Length;)
        {
            var skip = SkipNonCode(sql, i);
            if (skip >= 0) { i = skip; continue; }

            switch (sql[i])
            {
                case '(': depth++; break;
                case ')': depth--; break;
                default:
                    if (depth == 0
                        && string.Compare(sql, i, keyword, 0, keyword.Length, StringComparison.OrdinalIgnoreCase) == 0
                        && IsBoundary(sql, i - 1) && IsBoundary(sql, i + keyword.Length))
                        return i;
                    break;
            }
            i++;
        }
        return -1;
    }

    public static string FirstWord(string sql)
    {
        var i = SkipWhitespaceAndComments(sql, 0);
        var start = i;
        while (i < sql.Length && (char.IsLetter(sql[i]) || sql[i] == '_')) i++;
        return sql[start..i].ToUpperInvariant();
    }

    /// Reads a possibly quoted, possibly schema-qualified table reference starting at <paramref name="from"/>.
    public static (string? Schema, string Name, int Start, int End) ReadTableRef(string sql, int from)
    {
        var i = SkipWhitespaceAndComments(sql, from);
        var start = i;
        var parts = new List<string>();
        while (i < sql.Length)
        {
            if (sql[i] == '"')
            {
                var close = i + 1;
                while (close < sql.Length && !(sql[close] == '"' && (close + 1 >= sql.Length || sql[close + 1] != '"')))
                    close += sql[close] == '"' ? 2 : 1;
                parts.Add(sql[(i + 1)..close].Replace("\"\"", "\""));
                i = close + 1;
            }
            else
            {
                var wordStart = i;
                while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] is '_' or '$')) i++;
                if (i == wordStart) break;
                parts.Add(sql[wordStart..i]);
            }
            if (i < sql.Length && sql[i] == '.') i++;
            else break;
        }
        return parts.Count switch
        {
            0 => (null, "", start, start),
            1 => (null, parts[0], start, i),
            _ => (parts[^2], parts[^1], start, i),
        };
    }

    /// Every identifier a statement names, quoted or bare, in the order they are written. Keywords,
    /// column names and function names come back among them: what this is for is asking a catalog
    /// whether it knows a name, and one that does not know `SELECT` is not troubled by being asked.
    public static IEnumerable<string> Identifiers(string sql)
    {
        for (var i = 0; i < sql.Length;)
        {
            if (sql[i] == '"')
            {
                var quoted = SkipNonCode(sql, i);
                // Unterminated, which is the client's problem rather than this one's: what is left
                // is not an identifier anything is named by.
                if (quoted > i + 1 && sql[quoted - 1] == '"')
                    yield return sql[(i + 1)..(quoted - 1)].Replace("\"\"", "\"");
                i = quoted;
                continue;
            }

            var skip = SkipNonCode(sql, i);
            if (skip >= 0) { i = skip; continue; }

            if (char.IsLetter(sql[i]) || sql[i] == '_')
            {
                var start = i;
                while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] is '_' or '$')) i++;
                yield return sql[start..i];
                continue;
            }
            i++;
        }
    }

    /// Whether a statement makes a table belonging to the connection rather than to the lake. Only
    /// ever asked of SQL duckpg rendered itself -- a client's `#t` and the gateway's own scratch are
    /// both written here -- so the keyword is known, and a false yes costs only a catalog scan.
    public static bool MakesTemporary(string sql) => FirstWord(sql) == "CREATE" && FindKeyword(sql, "TEMP") >= 0;

    public static string Quote(string identifier) => '"' + identifier.Replace("\"", "\"\"") + '"';

    public static string Literal(string value) => '\'' + value.Replace("'", "''") + '\'';

    static IEnumerable<int> TopLevel(string sql, char target)
    {
        var depth = 0;
        for (var i = 0; i < sql.Length;)
        {
            var skip = SkipNonCode(sql, i);
            if (skip >= 0) { i = skip; continue; }

            if (sql[i] == '(') depth++;
            else if (sql[i] == ')') depth--;
            else if (sql[i] == target && depth == 0) yield return i;
            i++;
        }
    }

    /// Index just past a string literal, quoted identifier or comment starting at i; -1 if code starts there.
    static int SkipNonCode(string sql, int i)
    {
        switch (sql[i])
        {
            case '\'':
            case '"':
                var quote = sql[i];
                var j = i + 1;
                while (j < sql.Length)
                {
                    if (sql[j] == quote)
                    {
                        if (j + 1 < sql.Length && sql[j + 1] == quote) { j += 2; continue; }
                        return j + 1;
                    }
                    j++;
                }
                return sql.Length;

            case '-' when i + 1 < sql.Length && sql[i + 1] == '-':
                var eol = sql.IndexOf('\n', i);
                return eol < 0 ? sql.Length : eol + 1;

            case '/' when i + 1 < sql.Length && sql[i + 1] == '*':
                var end = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
                return end < 0 ? sql.Length : end + 2;

            default:
                return -1;
        }
    }

    static int SkipWhitespaceAndComments(string sql, int i)
    {
        while (i < sql.Length)
        {
            if (char.IsWhiteSpace(sql[i])) { i++; continue; }
            if (sql[i] is '-' or '/')
            {
                var skip = SkipNonCode(sql, i);
                if (skip >= 0 && sql[i] != '\'' && sql[i] != '"') { i = skip; continue; }
            }
            break;
        }
        return i;
    }

    static bool IsBoundary(string sql, int i) =>
        i < 0 || i >= sql.Length || !(char.IsLetterOrDigit(sql[i]) || sql[i] is '_' or '$');

    /// An object's own name out of a multipart name written as text -- `[dbo].[order.lines]` names
    /// `order.lines`, so only a dot outside the quoting splits, and a doubled closer inside it is
    /// the character itself.
    public static string LastPart(string text)
    {
        var part = new StringBuilder();
        var close = '\0';
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (close != '\0')
            {
                if (c == close && i + 1 < text.Length && text[i + 1] == close) { part.Append(c); i++; }
                else if (c == close) close = '\0';
                else part.Append(c);
            }
            else if (c == '[') close = ']';
            else if (c == '"') close = '"';
            else if (c == '.') part.Clear();
            else part.Append(c);
        }
        return part.ToString();
    }
}
