// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Globalization;
using DbspNet.Core.Collections;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Tests.Sql;

/// <summary>
/// DuckDB 2.0.1's meaning where Logica's programs need it (step 5b2 of the Logica work), each value as DuckDB 2.0.1
/// gives it: <c>GROUP BY</c> of a position; <c>POWER</c> and <c>SQRT</c> of a DECIMAL; <c>mod</c>, <c>any_value</c>,
/// the trigonometric functions and <c>printf</c>; <c>ROW(a, b)</c> as a TUPLE and a <c>ROW(…)</c> type as a STRUCT;
/// a STRUCT cast by field name; VARCHAR cast to BOOLEAN, to a LIST and to a STRUCT; BOOLEAN cast to a number; the
/// text of a DOUBLE and a BOOLEAN under <see cref="SqlDialect.DuckDb"/>; and exact DOUBLE sums
/// (<see cref="CompileOptions.ExactDoubleSums"/>). The incremental checks against DuckDB are in
/// <c>EndToEnd/DuckDbSemanticsDuckDbTests</c>.
/// </summary>
public class DuckDbSemanticsTests
{
    /// <summary>The rows of <paramref name="sql"/> after the first step, each as its cells joined by <c>|</c>.</summary>
    private static string[] Rows(string sql, SqlDialect dialect = SqlDialect.Default)
    {
        var program = SqlProgram.Compile(["CREATE VIEW v AS " + sql], new HashSet<string>(["v"]), dialect: dialect);
        program.Step();
        return Text(program.Outputs["v"].CurrentView);
    }

    private static string[] Text(ZSet<StructuralRow, DbspNet.Core.Algebra.Z64> view) =>
    [
        .. view.SelectMany(kv => Enumerable.Repeat(
                string.Join("|", Enumerable.Range(0, kv.Key.Count).Select(i => Cell(kv.Key[i]))), (int)kv.Value.Value))
            .Order(StringComparer.Ordinal),
    ];

    private static string Cell(object? v) => v switch
    {
        null => "NULL",
        sbyte or byte or short or int or long => Convert.ToInt64(v, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        bool b => b ? "true" : "false",
        StructuralRow r => "[" + string.Join(", ", Enumerable.Range(0, r.Count).Select(i => Cell(r[i]))) + "]",
        _ => Convert.ToString(v, CultureInfo.InvariantCulture)!,
    };

    private static Exception Fails(string sql, SqlDialect dialect = SqlDialect.Default) => Record.Exception(() => Rows(sql, dialect))
        ?? throw new Xunit.Sdk.XunitException($"no error for {sql}");

    // ---- GROUP BY of a position ----

    [Fact]
    public void GroupByPosition_GroupsByTheSelectItem()
    {
        Assert.Equal(["0|1", "1|2"], Rows("SELECT x % 2 AS m, COUNT(*) AS c FROM (VALUES (1), (3), (4)) AS t(x) GROUP BY 1"));
        Assert.Equal(["1|a|1", "3|a|1", "4|b|1"],
            Rows("SELECT x, y, COUNT(*) FROM (VALUES (1, 'a'), (3, 'a'), (4, 'b')) AS t(x, y) GROUP BY 2, 1"));
    }

    [Fact]
    public void GroupByPosition_OutOfRange_IsAnError() =>
        Assert.Contains("GROUP BY position 3 is out of range (1..2)", Fails("SELECT x, COUNT(*) FROM (VALUES (1)) AS t(x) GROUP BY 3").Message);

    [Fact]
    public void GroupByPosition_Negative_IsOutOfRange_NotAConstant_ForDuckDb()
    {
        Assert.Contains("GROUP BY position -1 is out of range (1..2)", Fails("SELECT x, COUNT(*) FROM (VALUES (1)) AS t(x) GROUP BY -1", SqlDialect.DuckDb).Message);
        Assert.Equal(["2"], Rows("SELECT COUNT(*) FROM (VALUES (1), (3)) AS t(x) GROUP BY -1"));
    }

    [Fact]
    public void GroupByPosition_OfAnAggregate_IsAnError() =>
        Assert.Contains("aggregate functions are not allowed in a GROUP BY key",
            Fails("SELECT x, COUNT(*) FROM (VALUES (1)) AS t(x) GROUP BY 2").Message);

    // ---- functions ----

    [Fact]
    public void PowerAndSqrt_OfADecimal_AreItsValue() =>
        Assert.Equal(["2.23606797749979|2.23606797749979|1.5"], Rows("SELECT POWER(5, 0.5), CAST(POWER(5, 0.5) AS DOUBLE), SQRT(2.25)"));

    [Fact]
    public void Mod_IsThePercentOperator() =>
        Assert.Equal(["1|-1|15|-1.5|1|NULL"],
            Rows("SELECT mod(7, 3), mod(-7, 3), mod(7.5, 2), mod(CAST(-7.5 AS DOUBLE), 2), pow(1, 2), mod(CAST(NULL AS INT), 2)"));

    [Fact]
    public void AnyValue_IsTheSmallestValueOfTheGroup() =>
        Assert.Equal(["1|2", "2|NULL"],
            Rows("SELECT g, any_value(x) FROM (VALUES (1, NULL), (1, 3), (1, 2), (2, NULL)) AS t(g, x) GROUP BY g"));

    [Fact]
    public void Trigonometry_IsDuckDbs() =>
        Assert.Equal(
            ["0.8414709848078965|0.5403023058681398|1.5574077246549023|0.6420926159343306|0.5235987755982989|1.0471975511965979|0.7853981633974483|2.356194490192345|3.141592653589793|180|3.141592653589793|Infinity|NaN|NULL"],
            Rows("SELECT sin(1), cos(1), tan(1), cot(1), asin(0.5), acos(0.5), atan(1), atan2(1, -1), pi(), degrees(pi()), radians(180), cot(0), asin(2), sin(NULL)"));

    /// <summary>The functions on the typed path too: a view over a table of doubles, typed (atan2 takes y, then x).</summary>
    [Fact]
    public void Trigonometry_OnTheTypedPath_IsDuckDbs()
    {
        var program = SqlProgram.Compile(
            [
                "CREATE TABLE t (y DOUBLE NOT NULL, x DOUBLE)",
                "CREATE VIEW v AS SELECT atan2(y, x) AS a, cot(y) AS c, degrees(y) AS d, sin(x) AS s FROM t",
            ],
            new HashSet<string>(["v"]),
            options: new CompileOptions { TypeEligibleProgramViews = true });
        program.Table("t").Push([(new object?[] { 1.0, -1.0 }, 1L), (new object?[] { 1.0, null }, 1L)]);
        program.Step();
        Assert.Equal(["2.356194490192345|0.6420926159343306|57.29577951308232|-0.8414709848078965", "NULL|0.6420926159343306|57.29577951308232|NULL"],
            Text(program.Outputs["v"].CurrentView));
    }

    /// <summary>Each value as DuckDB 2.0.1 gives it (its fork of fmt's printf, flags and all).</summary>
    public static TheoryData<string, string> PrintfCases => new()
    {
        { "printf('%.3f', CAST(2 AS DOUBLE) / 3)", "0.667" },
        { "printf('[%-05d|%0-5d|%05.3d|%.0d|%.0x|%.d]', 42, 42, 7, 0, 0, 1234567)", "[00042|00042|00007|0|0|1.234.567]" },
        { "printf('[%.*f|%.*f|%.*d|%-3c|%3c|%05c]', -1, CAST(1.5 AS DOUBLE), 2, CAST(1.5 AS DOUBLE), -1, 7, 65, 65, 67)", "[2|1.50|7|  A|  A|0000C]" },
        { "printf('[%#.0e|%#.0f|%05f|%-6f|%+f|% f|%+5.1f]', CAST(3.0 AS DOUBLE), CAST(3.0 AS DOUBLE), CAST(1 AS DOUBLE) / 0, CAST(1 AS DOUBLE) / 0, CAST(1 AS DOUBLE) / 0, CAST(1 AS DOUBLE) / 0, CAST(0 AS DOUBLE) / 0)", "[3e+00|3.|inf00|inf   |+inf| inf| +nan]" },
        { "printf('[%5s|%.1s]', '😀', '😀x')", "[    😀|😀]" },
        { "printf('[%hd|%hx|%hhd|%hhx|%ld|%lld|%u|%u]', 70000, -1, 300, -1, 5, 6, 5, -1)", "[4464|ffff|44|ff|5|6|5|18446744073709551615]" },
        { "printf('[%b|%#b|%,d|%''d|%_d|%,.2f|%,x|%,d]', 5, 5, 1234567, 1234567, 1234567, CAST(1234567.891 AS DOUBLE), 1234567, -1234567)", "[101|0b101|1,234,567|1'234'567|1_234_567|1,234,567.89|1,234,567|-1,234,567]" },
        { "printf('[%a|%A|%.2a|%a|%a|%a|%a]', CAST(1.5 AS DOUBLE), CAST(1.5 AS DOUBLE), CAST(1.5 AS DOUBLE), CAST(0.0 AS DOUBLE), CAST(0.1 AS DOUBLE), CAST(-2.5 AS DOUBLE), CAST(1e-310 AS DOUBLE))", "[0x1.8000000000000p+0|0X1.8000000000000P+0|0x1.80p+0|0x0.0000000000000p+0|0x1.999999999999ap-4|-0x1.4000000000000p+1|0x0.012688b70e62bp-1022]" },
        { "printf('[%.1a|%.0a|%#.0a]', CAST(1.96875 AS DOUBLE), CAST(1.5 AS DOUBLE), CAST(1.5 AS DOUBLE))", "[0x2.0p+0|0x2p+0|0x2.p+0]" },
        { "printf('[%+x|%#5x|%-#8o|% x|%+o|%#.3o|%#o|%#x]', 255, 255, 8, 255, 8, 8, 0, 0)", "[+ff| 0xff|010     | ff|+10|010|0|0]" },
        { "printf('[%5.0e|%+e|% g|%010.2e|%010.3f|%-+8.2f|%+08.2f]', CAST(12345.0 AS DOUBLE), CAST(1.0 AS DOUBLE), CAST(1.0 AS DOUBLE), CAST(-12345.0 AS DOUBLE), CAST(-3.14159 AS DOUBLE), CAST(2.5 AS DOUBLE), CAST(2.5 AS DOUBLE))", "[1e+04|+1.000000e+00| 1|-01.23e+04|-00003.142|+2.50   |+0002.50]" },
        { "printf('[%c|%c|%x|%n]', 321, 97, true, 1)", "[A|a|1|1]" },
        { "printf('[%e|%E|%G|%F]', CAST(0 AS DOUBLE) / 0, CAST(1 AS DOUBLE) / 0, CAST(-1 AS DOUBLE) / 0, CAST(0 AS DOUBLE) / 0)", "[nan|INF|-INF|NAN]" },
        { "printf('[%,.3e|%,g|%.3d|%5.3d|%-5.3d|%+.3d|%.2d]', CAST(1234567.0 AS DOUBLE), CAST(1234567.0 AS DOUBLE), 7, 7, 7, 7, -5)", "[1.235e+06|1.23457e+06|007|  007|007  |+007|-05]" },
        { "printf('[%5s|%-5s|%.0s|%05s|%+s|% s|%ls|%hs]', 'ab', 'ab', 'ab', 'ab', 'x', 'y', 'a', 'b')", "[   ab|ab   ||   ab|x|y|a|b]" },
        { "printf('[%.20f|%.17g|%.25g|%g|%g|%g]', CAST(0.1 AS DOUBLE), CAST(0.1 AS DOUBLE), CAST(0.1 AS DOUBLE), CAST(1e-5 AS DOUBLE), CAST(1e16 AS DOUBLE), CAST(1e15 AS DOUBLE))", "[0.10000000000000000555|0.10000000000000001|0.1000000000000000055511151|1e-05|1e+16|1e+15]" },
        { "printf('[%*d|%-*d|%*d|%.*s]', 5, 1, 5, 2, -5, 3, 2, 'abc')", "[    1|2    |3    |ab]" },
        { "printf('[%.*d|%-*d|%.*d|%*d|%.*d]', -2147483648, 7, -3, 5, CAST(-3 AS HUGEINT), 1, CAST(-4 AS HUGEINT), 2, true, 3)", "[7|5  |1|2   |3]" },
        { "printf('[%3$s %1$s %2$s]', 'a', 'b', 'c')", "[c a b]" },
        { "printf('[%.0g|%.g|%.1g|%.3g|%g|%g]', CAST(1234.5678 AS DOUBLE), CAST(1234.5678 AS DOUBLE), CAST(1234.5678 AS DOUBLE), CAST(1234.5678 AS DOUBLE), CAST(0.0 AS DOUBLE), CAST(123456.0 AS DOUBLE))", "[1000|1000|1e+03|1.23e+03|0|123456]" },
        { "printf('[%s|%s|%hf|%lf|%Lf]', DATE '2020-01-02', TIMESTAMP '2020-01-02 03:04:05', CAST(1.5 AS DOUBLE), CAST(1.5 AS DOUBLE), CAST(1.5 AS DOUBLE))", "[2020-01-02|2020-01-02 03:04:05|1.500000|1.500000|1.500000]" },
        { "printf('%e|%g|%G', 12345.678, 0.0001, 1e20)", "1.234568e+04|0.0001|1E+20" },
        { "printf('%s|%-5s|%5s|%.2s', 'ab', 'cd', 'ef', 'ghij')", "ab|cd   |   ef|gh" },
        { "printf('%05d|%+d|% d|%-4d|%x|%X|%o|%#x|%%', 42, 42, 42, 42, 255, 255, 8, 255)", "00042|+42| 42|42  |ff|FF|10|0xff|%" },
        { "printf('%x|%o|%#o|%.3d|%+.2f|% .1f|%-+6d|', -255, 8, 0, 7, CAST(2.0 AS DOUBLE), CAST(2.25 AS DOUBLE), 3)", "ffffffffffffff01|10|0|007|+2.00| 2.2|+3    |" },
        { "printf('%e|%g|%g|%g|%G|%#g|%.0e|%10.3e|%g', CAST(0.0 AS DOUBLE), CAST(100000.0 AS DOUBLE), CAST(1000000.0 AS DOUBLE), CAST(0.00001 AS DOUBLE), CAST(1e-10 AS DOUBLE), CAST(1.5 AS DOUBLE), CAST(12345.0 AS DOUBLE), CAST(-1.5 AS DOUBLE), CAST(123456789.0 AS DOUBLE))",
            "0.000000e+00|100000|1e+06|1e-05|1E-10|1.50000|1e+04|-1.500e+00|1.23457e+08" },
        { "printf('%.2f|%.2f|%.1f|%.3g', CAST(0.125 AS DOUBLE), CAST(0.375 AS DOUBLE), CAST(0.05 AS DOUBLE), CAST(2.5e-5 AS DOUBLE))", "0.12|0.38|0.1|2.5e-05" },
        { "printf('%5.1f|%-8.2f|%08.3f|%*d', 3.14159, 2.5, -1.5, 5, 3)", "  3.1|2.50    |-001.500|    3" },
        { "printf('%1$s %1$s|%2$d', 'a', 7)", "a a|7" },
        { "printf('%s|%d|%.3f|%c|%F|%f', true, true, CAST(2.5 AS DECIMAL(4, 1)), 65, CAST(1 AS DOUBLE) / 0, CAST(0 AS DOUBLE) / 0)", "true|1|2.500|A|INF|nan" },
        { "printf('abc')", "abc" },
    };

    [Theory]
    [MemberData(nameof(PrintfCases))]
    public void Printf_IsDuckDbs(string call, string expected) => Assert.Equal([expected], Rows("SELECT " + call));

    [Fact]
    public void Printf_OfANull_IsNull() =>
        Assert.Equal(["NULL|NULL"], Rows("SELECT printf('%s', CAST(NULL AS VARCHAR)), printf(CAST(NULL AS VARCHAR), 1)"));

    [Theory]
    [InlineData("SELECT printf('%d', CAST(3.5 AS DOUBLE))", "Invalid type specifier \"d\" for formatting a value of type float")]
    [InlineData("SELECT printf('%f', 3)", "Invalid type specifier \"f\" for formatting a value of type int")]
    [InlineData("SELECT printf('%s', 1)", "Invalid type specifier \"s\" for formatting a value of type int")]
    [InlineData("SELECT printf('%d %d', 1)", "Argument index \"1\" out of range")]
    [InlineData("SELECT printf('%q', 1)", "Invalid type specifier \"q\" for formatting a value of type int")]
    [InlineData("SELECT printf('%s', [1])", "PRINTF does not format a value of type INTEGER[]")]
    [InlineData("SELECT printf('%1$s %s', 'a', 'b')", "cannot switch from manual to automatic argument indexing")]
    [InlineData("SELECT printf('%s %1$s', 'a', 'b')", "cannot switch from automatic to manual argument indexing")]
    [InlineData("SELECT printf('[%0$d]', 1)", "argument index out of range")]
    [InlineData("SELECT printf('%010,d', 1)", "Invalid type specifier \",\" for formatting a value of type int")]
    [InlineData("SELECT printf('abc%', 1)", "Invalid type specifier \"%\" for formatting a value of type int")]
    [InlineData("SELECT printf('%c', 'a')", "Invalid type specifier \"c\" for formatting a value of type string")]
    [InlineData("SELECT printf('%f', true)", "Invalid type specifier \"f\" for formatting a value of type int")]
    [InlineData("SELECT printf('[%*d]', 'a', 5)", "width is not integer")]
    [InlineData("SELECT printf('[%.*d]', 'a', 5)", "precision is not integer")]
    public void Printf_Refuses_AsDuckDbDoes(string sql, string message) => Assert.Contains(message, Fails(sql).Message);

    // fmt's limits (2026-12-20): a width or precision past the 32-bit int, from an argument of any width or written
    // in the format, is an error, not a string of that many characters (DbspNet ran out of memory on the width and
    // took a huge negative precision for 0). The comparison with DuckDB is in EndToEnd/DuckDbSemanticsDuckDbTests.
    [Theory]
    [InlineData("printf('[%*d]', 4294967296, 5)")]
    [InlineData("printf('[%*d]', CAST(4294967296 AS HUGEINT), 5)")]
    [InlineData("printf('[%*d]', 2147483648, 5)")]
    [InlineData("printf('[%*d]', -2147483648, 5)")]
    [InlineData("printf('[%*d]', -9223372036854775807 - 1, 5)")]
    [InlineData("printf('[%*d]', CAST('-170141183460469231731687303715884105728' AS HUGEINT), 5)")]
    [InlineData("printf('[%*s]', 4294967296, 'x')")]
    [InlineData("printf('[%.*d]', -4294967296, 7)")]
    [InlineData("printf('[%.*d]', -2147483649, 7)")]
    [InlineData("printf('[%.*d]', 2147483648, 7)")]
    [InlineData("printf('[%.*f]', CAST('170141183460469231731687303715884105727' AS HUGEINT), CAST(1.5 AS DOUBLE))")]
    [InlineData("printf('[%2147483648d]', 5)")]
    [InlineData("printf('[%.2147483648d]', 5)")]
    [InlineData("printf('[%99999999999$d]', 5)")]
    public void Printf_AWidthOrPrecisionPastAnInt_IsTooBig(string call)
    {
        var e = Fails("SELECT " + call);
        Assert.IsType<FormatException>(e);
        Assert.Equal("number is too big", e.Message);
    }

    // ---- ROW, TUPLE and STRUCT casts ----

    [Fact]
    public void Row_IsATuple_ThatCastsToAStructByPosition()
    {
        Assert.Equal(["[x, 5]|[1, a]"], Rows("SELECT CAST(ROW('x', 5) AS ROW(arg VARCHAR, value BIGINT)), ROW(1, 'a')"));
        var program = SqlProgram.Compile(["CREATE VIEW v AS SELECT ROW(1, 'a') AS r, CAST(ROW(1, 2) AS ROW(a INT, b BIGINT)) AS s"], new HashSet<string>(["v"]));
        Assert.Equal("TUPLE(INTEGER, VARCHAR) NOT NULL", program.Outputs["v"].Schema[0].Type.Display);
        Assert.Equal("STRUCT(a INTEGER, b BIGINT) NOT NULL", program.Outputs["v"].Schema[1].Type.Display);
    }

    /// <summary>DuckDB's name for the type of a row without names.</summary>
    [Fact]
    public void Tuple_IsAType()
    {
        Assert.Equal(["[x, 5]|[[1, [2]]]"], Rows("SELECT CAST(ROW('x', 5) AS TUPLE(VARCHAR, BIGINT)), CAST([ROW(1, ROW(2))] AS TUPLE(BIGINT, TUPLE(INT))[])"));
        var program = SqlProgram.Compile(["CREATE VIEW v AS SELECT CAST(NULL AS TUPLE(INT, TUPLE(VARCHAR, INT[]))) AS r"], new HashSet<string>(["v"]));
        Assert.Equal("TUPLE(INTEGER, TUPLE(VARCHAR, INTEGER[]))", program.Outputs["v"].Schema[0].Type.Display);
    }

    [Fact]
    public void StructCast_MapsTheFieldsByName() =>
        Assert.Equal(["[2, NULL]|[2, 1]"],
            Rows("SELECT {'b': 1, 'a': 2}::STRUCT(a INT, c INT), {'b': 1, 'A': 2}::STRUCT(a INT, b VARCHAR)"));

    [Fact]
    public void StructCast_OfListsOfStructs_MapsTheFieldsByName() =>
        Assert.Equal(["[[true, x], [false, y]]"],
            Rows("SELECT [{'name': 'x', 'flag': true}, {'name': 'y', 'flag': false}]::STRUCT(flag BOOLEAN, name VARCHAR)[]"));

    [Theory]
    [InlineData("SELECT ROW(1, 2)::STRUCT(a INT, b INT, c INT)", "Cannot cast STRUCTs of different size")]
    [InlineData("SELECT {'x': 1}::STRUCT(a INT)", "STRUCT to STRUCT cast must have at least one matching member")]
    [InlineData("SELECT {'a': [1]}::STRUCT(a INT)", "cannot cast STRUCT(a INTEGER[]) NOT NULL to STRUCT(a INTEGER) NOT NULL")]
    [InlineData("SELECT CAST(1 AS ROW(a INT NOT NULL))", "field 'a' of a ROW type outside a table's columns is a STRUCT field, which cannot be NOT NULL")]
    public void StructCast_Refuses_AsDuckDbDoes(string sql, string message) => Assert.Contains(message, Fails(sql).Message);

    // ---- casts from text and of booleans ----

    [Fact]
    public void TextToBoolean_ReadsDuckDbsWords()
    {
        Assert.Equal(["true|false|true|true|false|false|NULL"],
            Rows("SELECT 'y'::BOOLEAN, 'NO'::BOOLEAN, '1'::BOOLEAN, 'True'::BOOLEAN, 'f'::BOOLEAN, '0'::BOOLEAN, TRY_CAST(' true' AS BOOLEAN)"));
        Assert.Contains("Could not convert string 'abc' to BOOL", Fails("SELECT 'abc'::BOOLEAN").Message);
    }

    [Fact]
    public void BooleanToNumber_IsOneOrZero() =>
        Assert.Equal(["1|0|1|0|100"], Rows("SELECT CAST(true AS BIGINT), CAST(false AS INT), CAST(true AS DOUBLE), CAST(false AS REAL), CAST(true AS DECIMAL(5, 2))"));

    [Fact]
    public void TextToNested_ReadsDuckDbsLayout()
    {
        Assert.Equal(["[1, [1, 2], [A, [1, 2, 3]]]"],
            Rows("""SELECT '{"a": 1, "b": [1,2], "c": {"d": "A", "e": [1,2,3]}}'::STRUCT(a DOUBLE, b DOUBLE[], c STRUCT(d VARCHAR, e DOUBLE[]))"""));
        Assert.Equal(["[1, NULL, 3]|[]|[a,b, c]|[1, 2]|[NULL, x]"],
            Rows("""SELECT '[1, NULL, 3]'::INT[], '[ ]'::INT[], '["a,b", c]'::VARCHAR[], '(1, 2)'::STRUCT(a INT, b INT), '{b: x}'::STRUCT(a INT, b VARCHAR)"""));
        Assert.Equal(["NULL|[NULL]|NULL|[1, NULL]|[1, 2, NULL]|[[1], [NULL]]"],
            Rows("SELECT TRY_CAST('{A: 1}' AS STRUCT(a INT)), TRY_CAST('{a: x}' AS STRUCT(a INT)), TRY_CAST('{b: 1}' AS STRUCT(a INT)), TRY_CAST('[1, x]' AS INT[]), TRY_CAST('[1,2,]' AS INT[]), TRY_CAST('[[1],[x]]' AS INT[][])"));
    }

    [Theory]
    [InlineData("SELECT '{a: 1, a: 2}'::STRUCT(a INT)", "Type VARCHAR with value '{a: 1, a: 2}' can't be cast to the destination type STRUCT(a INTEGER)")]
    [InlineData("SELECT '[1, 2'::INT[]", "Type VARCHAR with value '[1, 2' can't be cast to the destination type INTEGER[]")]
    [InlineData("SELECT '(1, 2, 3)'::STRUCT(a INT, b INT)", "can't be cast to the destination type STRUCT(a INTEGER, b INTEGER)")]
    public void TextToNested_Refuses_AsDuckDbDoes(string sql, string message) => Assert.Contains(message, Fails(sql).Message);

    // ---- the DuckDB dialect's text ----

    public static TheoryData<string, string> DuckDbText => new()
    {
        { "CAST(3.0 AS DOUBLE)", "3.0" },
        { "CAST(0.0001 AS DOUBLE)", "0.0001" },
        { "CAST(0.00001 AS DOUBLE)", "1e-05" },
        { "CAST(12340000000.0 AS DOUBLE)", "12340000000.0" },
        { "CAST(1e15 AS DOUBLE)", "1000000000000000.0" },
        { "CAST(1e16 AS DOUBLE)", "1e+16" },
        { "CAST(123456789012345678.0 AS DOUBLE)", "1.2345678901234568e+17" },
        { "CAST(1.5e-7 AS DOUBLE)", "1.5e-07" },
        { "CAST(1e300 AS DOUBLE)", "1e+300" },
        { "CAST(-9.265358966049026e-05 AS DOUBLE)", "-9.265358966049026e-05" },
        { "CAST(1 AS DOUBLE) / 3", "0.3333333333333333" },
        { "CAST(1 AS DOUBLE) / 0", "inf" },
        { "CAST(-1 AS DOUBLE) / 0", "-inf" },
        { "CAST(0 AS DOUBLE) / 0", "nan" },
        { "CAST(0.1 AS REAL)", "0.1" },
        { "CAST(1e10 AS REAL)", "10000000000.0" },
        { "CAST(0.00001 AS REAL)", "1e-05" },
        { "true", "true" },
        { "false", "false" },
    };

    [Theory]
    [MemberData(nameof(DuckDbText))]
    public void DuckDbDialect_WritesNumbersAndBooleansAsDuckDb(string value, string text) =>
        Assert.Equal([text], Rows($"SELECT CAST({value} AS VARCHAR)", SqlDialect.DuckDb));

    /// <summary>The DuckDB dialect's text also where the cast is built only when the query is compiled (the elements
    /// of array_to_string, a struct's fields, a list's elements) and where text is written into a buffer (concat_ws,
    /// md5 of a || chain).</summary>
    [Fact]
    public void DuckDbDialect_WritesTheTextOfPartsAndBuffersAsDuckDb() =>
        Assert.Equal(["1e-05,1e+16|true,false|[true, 1e-05]|[1e-05]|1e-05,true|b326b5062b2f0e69046810717534cb09"],
            Rows("""
                SELECT array_to_string([CAST(0.00001 AS DOUBLE), 1e16], ','), array_to_string([true, false], ','),
                    CAST({'a': true, 'b': CAST(0.00001 AS DOUBLE)} AS STRUCT(a VARCHAR, b VARCHAR)),
                    CAST([CAST(0.00001 AS DOUBLE)] AS VARCHAR[]),
                    concat_ws(',', CAST(CAST(0.00001 AS DOUBLE) AS VARCHAR), CAST(true AS VARCHAR)),
                    md5(CAST(true AS VARCHAR) || '')
                """, SqlDialect.DuckDb));

    [Fact]
    public void DefaultDialect_WritesThemAsFeldera() =>
        Assert.Equal(["0.00001|1e300|NaN|TRUE"],
            Rows("SELECT CAST(CAST(0.00001 AS DOUBLE) AS VARCHAR), CAST(CAST(1e300 AS DOUBLE) AS VARCHAR), CAST(CAST(0 AS DOUBLE) / 0 AS VARCHAR), CAST(true AS VARCHAR)"));

    // ---- exact DOUBLE sums ----

    /// <summary>SUM, AVG and STDDEV_POP of x by g after three steps: 1e20 and 1 in, then 1e20 out. The group holds
    /// 1 alone; a running sum of doubles lost it to rounding when 1e20 was in.</summary>
    private static string[] SumsAfterARetraction(bool exact, bool typedEligible, string select = "SUM(x) AS s, AVG(x) AS a, STDDEV_POP(x) AS d")
    {
        var program = SqlProgram.Compile(
            [
                "CREATE TABLE t (g INT NOT NULL, x DOUBLE NOT NULL)",
                $"CREATE VIEW v AS SELECT g, {select} FROM t GROUP BY g",
            ],
            new HashSet<string>(["v"]),
            options: new CompileOptions { ExactDoubleSums = exact, TypeEligibleProgramViews = typedEligible });
        program.Table("t").Push([(new object?[] { 1, 1e20 }, 1L)]);
        program.Step();
        program.Table("t").Push([(new object?[] { 1, 1.0 }, 1L)]);
        program.Step();
        program.Table("t").Push([(new object?[] { 1, 1e20 }, -1L)]);
        program.Step();
        return Text(program.Outputs["v"].CurrentView);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExactDoubleSums_AreOfTheRowsAlone(bool typedEligible) =>
        Assert.Equal(["1|1|1|0"], SumsAfterARetraction(exact: true, typedEligible));

    /// <summary>1e20, 1 and −1e20 in one step: their sum is 1, which a double sum in any order of the three misses
    /// unless 1 comes last.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExactDoubleSums_OfCancellingRows_AreExact(bool typedEligible)
    {
        var program = SqlProgram.Compile(
            [
                "CREATE TABLE t (g INT NOT NULL, x DOUBLE NOT NULL)",
                "CREATE VIEW v AS SELECT g, SUM(x) AS s, AVG(x) * 3 AS a FROM t GROUP BY g",
            ],
            new HashSet<string>(["v"]),
            options: new CompileOptions { ExactDoubleSums = true, TypeEligibleProgramViews = typedEligible });
        program.Table("t").Push([(new object?[] { 1, 1e20 }, 1L), (new object?[] { 1, 1.0 }, 1L), (new object?[] { 1, -1e20 }, 1L)]);
        program.Step();
        Assert.Equal(["1|1|1"], Text(program.Outputs["v"].CurrentView));
    }

    /// <summary>VARIANCE and STDDEV of exact moments, rounded once: the two-moment formula over rounded moments
    /// would cancel every digit of 1e9 + 1, + 2, + 3 (DuckDB's Welford gives 1 and 0.6667 as here).</summary>
    [Fact]
    public void ExactDoubleSums_GiveExactVariances()
    {
        var program = SqlProgram.Compile(
            [
                "CREATE TABLE t (g INT NOT NULL, x DOUBLE NOT NULL)",
                "CREATE VIEW v AS SELECT g, VAR_SAMP(x), VAR_POP(x), STDDEV_SAMP(x) FROM t GROUP BY g",
            ],
            new HashSet<string>(["v"]),
            options: new CompileOptions { ExactDoubleSums = true });
        program.Table("t").Push([(new object?[] { 1, 1e9 + 1 }, 1L), (new object?[] { 1, 1e9 + 2 }, 1L), (new object?[] { 1, 1e9 + 3 }, 1L)]);
        program.Table("t").Push([(new object?[] { 2, 100000000.1 }, 1L), (new object?[] { 2, 100000000.2 }, 1L)]);
        program.Step();
        var rows = Text(program.Outputs["v"].CurrentView);
        Assert.Equal("1|1|0.6666666666666666|1", rows[0]);
        var group2 = rows[1].Split('|').Skip(1).Select(s => double.Parse(s, CultureInfo.InvariantCulture)).ToArray();
        Assert.Equal(0.005, group2[0], 1e-8);
        Assert.Equal(0.0025, group2[1], 1e-8);
    }

    /// <summary>Without the option a running double keeps its history: the typed path's linear SUM and AVG lost the
    /// 1 added beside 1e20, which the option keeps.</summary>
    [Theory]
    [InlineData("SUM(x)")]
    [InlineData("AVG(x)")]
    public void WithoutExactDoubleSums_ARunningSumKeepsItsHistory(string aggregate)
    {
        Assert.Equal(["1|0"], SumsAfterARetraction(exact: false, typedEligible: true, aggregate));
        Assert.Equal(["1|1"], SumsAfterARetraction(exact: true, typedEligible: true, aggregate));
    }
}
