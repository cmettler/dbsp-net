// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Globalization;
using System.Numerics;
using System.Text;
using DuckDB.NET.Data;

namespace DbspNet.Tests.EndToEnd;

/// <summary>
/// The one difference the DuckDB oracle tests accept between DbspNet's rows and DuckDB's (decided with the user on
/// 2026-12-21, docs/design-hugeint.md): the DOUBLE of an AVG over DuckDB's 128-bit state (of an INTEGER, a BIGINT, a
/// HUGEINT or a DECIMAL of 5 to 38 digits; grouped, with FILTER or DISTINCT, in a window, or <c>list_avg</c>), which
/// DuckDB finalizes in <c>long double</c>. DbspNet computes it on every platform as DuckDB does where that is a double
/// (Windows, macOS on arm64); where it is wider (Linux), DuckDB's last bit may differ.
/// <para>A differing cell is accepted only if DbspNet's value is <see cref="LongDoubleAverage.Mean"/> at 53 bits and
/// DuckDB's the same at the platform's width (<see cref="LongDoubleAverage.PlatformPrecision"/>), the two different,
/// both computed from the cell's exact state, which DuckDB gives: the query once more with each AVG replaced by its
/// argument's type, the exact sum of its mantissas and its count (<see cref="StateSql"/>). DuckDB's rows, ours and the
/// states' are paired by their other cells, which must be equal; every other difference fails, as does an AVG of a
/// SMALLINT, a DECIMAL of up to 4 digits or a DOUBLE (computed in double everywhere). Where DuckDB's long double is a
/// double nothing is accepted: there its AVG is DbspNet's, so the comparison is exact (Windows).</para>
/// </summary>
internal static class PlatformAverages
{
    /// <summary>The start of a state cell: <c>avgstate:TYPE:SUM:COUNT</c>.</summary>
    public const string Marker = "avgstate:";

    /// <summary>Budget of the search that pairs DuckDB's rows with ours and with the states.</summary>
    private const int PairingBudget = 100_000;

    private static readonly HashSet<string> Averages = new(["avg", "mean"], StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> ListAggregates =
        new(["list_aggregate", "list_aggr", "array_aggregate", "array_aggr", "aggregate"], StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether a cell is a state of <see cref="StateSql"/>.</summary>
    public static bool IsState(string cell) => cell.StartsWith(Marker, StringComparison.Ordinal);

    /// <summary>
    /// Whether DbspNet's rows <paramref name="actual"/> differ from DuckDB's <paramref name="expected"/> for
    /// <paramref name="duckDbSql"/> only in AVGs whose DOUBLEs are the 53-bit and the platform's long double results of
    /// the same state (see the class); <paramref name="query"/> runs a query on the DuckDB of
    /// <paramref name="expected"/>, over the same data, and gives its rows as the test writes them (cells joined by
    /// <c>|</c>, a state cell as its text). Where not, <paramref name="why"/> says why, for the failure message.
    /// </summary>
    public static bool Accepts(
        Dictionary<string, long> expected,
        Dictionary<string, long> actual,
        int columns,
        string duckDbSql,
        Func<string, Dictionary<string, long>> query,
        out string why) =>
        Accepts(expected, actual, columns, () => StateSql(duckDbSql) is { } stateSql ? query(stateSql) : null, out why);

    /// <summary>As the other overload, the states' rows given by <paramref name="states"/> (null where the query has no
    /// AVG): the oracle's query with each AVG replaced as <see cref="StateSql"/> replaces it.</summary>
    public static bool Accepts(
        Dictionary<string, long> expected,
        Dictionary<string, long> actual,
        int columns,
        Func<Dictionary<string, long>?> states,
        out string why)
    {
        why = string.Empty;
        var precision = LongDoubleAverage.PlatformPrecision;
        if (precision == 53)
        {
            // DuckDB's long double is a double here: its AVG is DbspNet's, so there is nothing to accept.
            return false;
        }

        Dictionary<string, long>? rows;
        try
        {
            rows = states();
        }
        catch (DuckDBException e)
        {
            why = $"\n  (the AVGs' states could not be read: {e.Message})";
            return false;
        }

        return rows is not null && Accepts(expected, actual, rows, columns, precision, out why);
    }

    /// <summary>The acceptance where DuckDB's long double has <paramref name="precision"/> bits, from the states'
    /// rows.</summary>
    internal static bool Accepts(
        Dictionary<string, long> expected,
        Dictionary<string, long> actual,
        Dictionary<string, long> states,
        int columns,
        int precision,
        out string why)
    {
        why = string.Empty;
        var duckRows = Rows(expected, columns);
        var ourRows = Rows(actual, columns);
        var stateRows = Rows(states, columns);
        if (duckRows is null || ourRows is null || stateRows is null)
        {
            why = Because($"a row is not {columns} cells, or has a weight below 1");
            return false;
        }

        var stateColumns = Enumerable.Range(0, columns).Where(j => stateRows.Any(r => IsState(r.Cells[j]))).ToArray();
        if (stateColumns.Length == 0)
        {
            why = Because("the query has no AVG as a column");
            return false;
        }

        if (stateRows.Any(r => stateColumns.Any(j => !IsState(r.Cells[j]) && r.Cells[j] != "NULL")))
        {
            why = Because("a column holds an AVG and something else");
            return false;
        }

        // Paired by the other cells, which must be equal.
        string Key(Row r) => string.Join('\u001f', Enumerable.Range(0, columns).Where(j => !stateColumns.Contains(j)).Select(j => r.Cells[j]));
        var keys = duckRows.Select(Key).Concat(ourRows.Select(Key)).Concat(stateRows.Select(Key)).Distinct(StringComparer.Ordinal);
        var budget = PairingBudget;
        foreach (var key in keys)
        {
            var duck = duckRows.Where(r => Key(r) == key).ToList();
            var ours = ourRows.Where(r => Key(r) == key).ToList();
            var state = stateRows.Where(r => Key(r) == key).ToList();
            if (duck.Sum(r => r.Count) != ours.Sum(r => r.Count) || duck.Sum(r => r.Count) != state.Sum(r => r.Count))
            {
                why = Because("the rows differ in more than AVGs");
                return false;
            }

            if (!Pair(duck, ours, state, stateColumns, precision, ref budget))
            {
                why = Because(budget < 0
                    ? "too many ways to pair the rows"
                    : $"an AVG differs other than as the 53-bit and the {precision}-bit long double means of its state");
                return false;
            }
        }

        return true;
    }

    private static string Because(string reason) => $"\n  (not DuckDB's long double AVG either: {reason})";

    /// <summary>
    /// <paramref name="sql"/> with every AVG replaced by its state as text, <c>avgstate:TYPE:SUM:COUNT</c> (NULL where
    /// the AVG is NULL): the argument's DuckDB type, the exact sum of its mantissas as a HUGEINT (from the argument's
    /// text without its point; DuckDB's sum state is a HUGEINT, so both raise past it alike) and the count of its
    /// non-NULL values, under the same FILTER, OVER and DISTINCT. <c>AVG</c>, <c>mean</c>, <c>list_avg</c> and
    /// <c>list_aggregate(l, 'avg')</c> with its aliases, outside literals and quoted names; an AVG with an ORDER BY or
    /// more than one argument is left as it is. Null where there is none.
    /// </summary>
    public static string? StateSql(string sql)
    {
        var result = new StringBuilder(sql.Length * 2);
        var found = false;
        var i = 0;
        while (i < sql.Length)
        {
            var c = sql[i];
            if (c is '\'' or '"')
            {
                var end = SkipQuoted(sql, i);
                result.Append(sql, i, end - i);
                i = end;
                continue;
            }

            if (!IsWordStart(c) || (i > 0 && (IsWordPart(sql[i - 1]) || sql[i - 1] == '.')))
            {
                result.Append(c);
                i++;
                continue;
            }

            var wordEnd = WordEnd(sql, i);
            var word = sql[i..wordEnd];
            var open = SkipSpace(sql, wordEnd);
            if (open < sql.Length && sql[open] == '(' && TryState(sql, word, open, out var state, out var next))
            {
                result.Append(state);
                found = true;
                i = next;
                continue;
            }

            result.Append(word);
            i = wordEnd;
        }

        return found ? result.ToString() : null;
    }

    /// <summary>The state of the call of <paramref name="name"/> whose arguments open at <paramref name="open"/>, and
    /// where the text after it (its FILTER and OVER) ends.</summary>
    private static bool TryState(string sql, string name, int open, out string state, out int next)
    {
        state = string.Empty;
        next = open;
        var close = Matching(sql, open);
        if (close < 0)
        {
            return false;
        }

        var arguments = sql[(open + 1)..close].Trim();
        if (Averages.Contains(name))
        {
            var distinct = string.Empty;
            if (StartsWithWord(arguments, "DISTINCT"))
            {
                distinct = "DISTINCT ";
                arguments = arguments["DISTINCT".Length..].Trim();
            }
            else if (StartsWithWord(arguments, "ALL"))
            {
                arguments = arguments["ALL".Length..].Trim();
            }

            if (arguments.Length == 0 || TopLevel(arguments).Count > 1 || HasTopLevelWord(arguments, "ORDER"))
            {
                return false;
            }

            // FILTER (...) and OVER (...) or OVER a window's name, as written.
            var end = close + 1;
            var clauses = string.Empty;
            foreach (var keyword in new[] { "FILTER", "OVER" })
            {
                var at = SkipSpace(sql, end);
                if (!WordAt(sql, at, keyword))
                {
                    continue;
                }

                var body = SkipSpace(sql, at + keyword.Length);
                if (body < sql.Length && sql[body] == '(')
                {
                    var bodyEnd = Matching(sql, body);
                    if (bodyEnd < 0)
                    {
                        return false;
                    }

                    clauses += $" {keyword} {sql[body..(bodyEnd + 1)]}";
                    end = bodyEnd + 1;
                }
                else if (keyword == "OVER" && body < sql.Length && IsWordStart(sql[body]))
                {
                    clauses += $" OVER {sql[body..WordEnd(sql, body)]}";
                    end = WordEnd(sql, body);
                }
                else
                {
                    return false;
                }
            }

            state = $"('{Marker}' || MIN(typeof({arguments})){clauses} || ':' || CAST(SUM({distinct}{MantissaOf(arguments)}){clauses} AS VARCHAR) " +
                    $"|| ':' || CAST(COUNT({distinct}{arguments}){clauses} AS VARCHAR))";
            next = end;
            return true;
        }

        string list;
        if (name.Equals("list_avg", StringComparison.OrdinalIgnoreCase))
        {
            list = arguments;
        }
        else if (ListAggregates.Contains(name)
                 && TopLevel(arguments) is [var first, var function]
                 && function.Trim() is "'avg'" or "'mean'" or "'AVG'" or "'MEAN'")
        {
            list = first.Trim();
        }
        else
        {
            return false;
        }

        const string v = "avgstate_v";
        state = $"('{Marker}' || typeof({list}) || ':' || CAST(list_sum(list_transform({list}, lambda {v}: {MantissaOf(v)})) AS VARCHAR) " +
                $"|| ':' || CAST(len(list_filter({list}, lambda {v}: {v} IS NOT NULL)) AS VARCHAR))";
        next = close + 1;
        return true;
    }

    /// <summary>An integer's or a DECIMAL's mantissa as a HUGEINT: its text without the point (DuckDB writes a
    /// DECIMAL with all its scale's digits, <c>.5000</c> for 0.5 of a DECIMAL(4,4)).</summary>
    private static string MantissaOf(string argument) => $"TRY_CAST(replace(CAST(({argument}) AS VARCHAR), '.', '') AS HUGEINT)";

    /// <summary>The scale of an AVG whose state is DuckDB's 128-bit one, by its argument's type (a list's element type
    /// for <c>list_avg</c>); null for another type.</summary>
    internal static int? HugeintStateScale(string type)
    {
        var t = type.Trim();
        if (t.EndsWith(']'))
        {
            t = t[..t.LastIndexOf('[')];
        }

        if (t is "INTEGER" or "BIGINT" or "HUGEINT")
        {
            return 0;
        }

        if (t.StartsWith("DECIMAL(", StringComparison.Ordinal) && t.EndsWith(')')
            && t["DECIMAL(".Length..^1].Split(',') is [var width, var scale]
            && int.TryParse(width, NumberStyles.None, CultureInfo.InvariantCulture, out var w)
            && int.TryParse(scale, NumberStyles.None, CultureInfo.InvariantCulture, out var s))
        {
            // Up to 4 digits DuckDB's state is a BIGINT and its mean a double's (IntegerAverageOperation).
            return w >= 5 ? s : null;
        }

        return null;
    }

    /// <summary>Whether the AVG of state <paramref name="state"/> is <paramref name="ours"/> at 53 bits and
    /// <paramref name="duck"/> at <paramref name="precision"/> bits, the two different.</summary>
    internal static bool Explains(string state, string duck, string ours, int precision)
    {
        if (!IsState(state)
            || state[Marker.Length..].Split(':') is not [var type, var sumText, var countText]
            || HugeintStateScale(type) is not { } scale
            || !BigInteger.TryParse(sumText, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var sum)
            || !BigInteger.TryParse(countText, NumberStyles.None, CultureInfo.InvariantCulture, out var count)
            || count.IsZero
            || !double.TryParse(duck, NumberStyles.Float, CultureInfo.InvariantCulture, out var duckValue)
            || !double.TryParse(ours, NumberStyles.Float, CultureInfo.InvariantCulture, out var ourValue))
        {
            return false;
        }

        var narrow = LongDoubleAverage.Mean(sum, count, scale, 53);
        var wide = LongDoubleAverage.Mean(sum, count, scale, precision);
        return Bits(ourValue) == Bits(narrow) && Bits(duckValue) == Bits(wide) && Bits(narrow) != Bits(wide);

        static long Bits(double d) => BitConverter.DoubleToInt64Bits(d);
    }

    /// <summary>Pairs each of DuckDB's rows with one of ours and one state row, each used as often as it counts, so
    /// that every AVG cell where DuckDB's and ours differ is <see cref="Explains">explained</see> by its state.</summary>
    private static bool Pair(List<Row> duck, List<Row> ours, List<Row> states, int[] stateColumns, int precision, ref int budget)
    {
        var duckLeft = duck.Select(r => r.Count).ToArray();
        var oursLeft = ours.Select(r => r.Count).ToArray();
        var statesLeft = states.Select(r => r.Count).ToArray();
        var explained = new Dictionary<(int, int, int), bool>();
        var left = budget;
        var paired = Assign();
        budget = left;
        return paired;

        bool Assign()
        {
            if (--left < 0)
            {
                return false;
            }

            var d = Array.FindIndex(duckLeft, n => n > 0);
            if (d < 0)
            {
                return true;
            }

            for (var o = 0; o < ours.Count; o++)
            {
                for (var s = 0; s < states.Count && oursLeft[o] > 0; s++)
                {
                    if (statesLeft[s] == 0 || !Compatible(d, o, s))
                    {
                        continue;
                    }

                    duckLeft[d]--;
                    oursLeft[o]--;
                    statesLeft[s]--;
                    if (Assign())
                    {
                        return true;
                    }

                    duckLeft[d]++;
                    oursLeft[o]++;
                    statesLeft[s]++;
                    if (left < 0)
                    {
                        return false;
                    }
                }
            }

            return false;
        }

        bool Compatible(int d, int o, int s)
        {
            if (!explained.TryGetValue((d, o, s), out var result))
            {
                result = stateColumns.All(j =>
                    duck[d].Cells[j] == ours[o].Cells[j] || Explains(states[s].Cells[j], duck[d].Cells[j], ours[o].Cells[j], precision));
                explained[(d, o, s)] = result;
            }

            return result;
        }
    }

    private sealed record Row(string[] Cells, long Count);

    /// <summary>The rows of a test's multiset, each split into its cells; null if one is not
    /// <paramref name="columns"/> cells or its weight is below 1.</summary>
    private static List<Row>? Rows(Dictionary<string, long> rows, int columns)
    {
        var result = new List<Row>();
        foreach (var (key, count) in rows)
        {
            var cells = key.Split('|');
            if (cells.Length != columns || count < 1)
            {
                return null;
            }

            result.Add(new Row(cells, count));
        }

        return result;
    }

    private static bool IsWordStart(char c) => char.IsAsciiLetter(c) || c == '_';

    private static bool IsWordPart(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';

    private static int WordEnd(string sql, int start)
    {
        var end = start;
        while (end < sql.Length && IsWordPart(sql[end]))
        {
            end++;
        }

        return end;
    }

    private static int SkipSpace(string sql, int at)
    {
        while (at < sql.Length && char.IsWhiteSpace(sql[at]))
        {
            at++;
        }

        return at;
    }

    private static bool WordAt(string sql, int at, string word) =>
        at + word.Length <= sql.Length
        && string.Compare(sql, at, word, 0, word.Length, StringComparison.OrdinalIgnoreCase) == 0
        && (at + word.Length == sql.Length || !IsWordPart(sql[at + word.Length]));

    private static bool StartsWithWord(string text, string word) => WordAt(text, 0, word);

    /// <summary>Past the literal or quoted name that starts at <paramref name="start"/> (a doubled quote inside).</summary>
    private static int SkipQuoted(string sql, int start)
    {
        var quote = sql[start];
        var i = start + 1;
        while (i < sql.Length)
        {
            if (sql[i] == quote)
            {
                if (i + 1 < sql.Length && sql[i + 1] == quote)
                {
                    i += 2;
                    continue;
                }

                return i + 1;
            }

            i++;
        }

        return sql.Length;
    }

    /// <summary>The position of the bracket that closes the one at <paramref name="open"/>, past literals; -1 if
    /// none.</summary>
    private static int Matching(string sql, int open)
    {
        var depth = 0;
        var i = open;
        while (i < sql.Length)
        {
            var c = sql[i];
            if (c is '\'' or '"')
            {
                i = SkipQuoted(sql, i);
                continue;
            }

            if (c is '(' or '[' or '{')
            {
                depth++;
            }
            else if (c is ')' or ']' or '}' && --depth == 0)
            {
                return i;
            }

            i++;
        }

        return -1;
    }

    /// <summary><paramref name="text"/> split at its top-level commas.</summary>
    internal static List<string> TopLevel(string text)
    {
        var parts = new List<string>();
        var depth = 0;
        var start = 0;
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (c is '\'' or '"')
            {
                i = SkipQuoted(text, i);
                continue;
            }

            if (c is '(' or '[' or '{')
            {
                depth++;
            }
            else if (c is ')' or ']' or '}')
            {
                depth--;
            }
            else if (c == ',' && depth == 0)
            {
                parts.Add(text[start..i]);
                start = i + 1;
            }

            i++;
        }

        parts.Add(text[start..]);
        return parts;
    }

    /// <summary>Whether <paramref name="word"/> stands in <paramref name="text"/> outside brackets and literals.</summary>
    private static bool HasTopLevelWord(string text, string word)
    {
        var depth = 0;
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (c is '\'' or '"')
            {
                i = SkipQuoted(text, i);
                continue;
            }

            if (c is '(' or '[' or '{')
            {
                depth++;
            }
            else if (c is ')' or ']' or '}')
            {
                depth--;
            }
            else if (depth == 0 && IsWordStart(c) && (i == 0 || !IsWordPart(text[i - 1])))
            {
                if (WordAt(text, i, word))
                {
                    return true;
                }

                i = WordEnd(text, i);
                continue;
            }

            i++;
        }

        return false;
    }
}
