// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
namespace DbspNet.Sql.TypeSystem;

/// <summary>
/// The behaviours SQL leaves implementation-defined, as a unit: pick the target engine whose
/// results a program must reproduce. (Named <c>NumericDialect</c> until it covered more than
/// numbers.)
/// </summary>
/// <remarks>
/// <para>What a dialect decides:</para>
/// <list type="bullet">
/// <item><description><b><c>CAST(numeric AS TIMESTAMP)</c>:</b> the unit of the number.
/// <see cref="Default"/> reads microseconds since the epoch (<c>Timestamp</c>'s native
/// unit). <see cref="Feldera"/> reads milliseconds. Integers convert exactly, and
/// floating-point values round half-even to the microsecond, as Feldera's sqllib does.</description></item>
/// <item><description><b>DECIMAL division:</b> how the quotient is cut to the result
/// scale. <see cref="Default"/> rounds half-even. <see cref="Feldera"/> rounds toward
/// zero, so a later <c>ROUND(…, n)</c> sees the truncated digits rather than an
/// already-rounded quotient. With half-even, <c>ROUND(0.05844998…, 4)</c> computed through
/// a scale-6 quotient gives 0.0585. Feldera, and the exact value, give 0.0584.</description></item>
/// <item><description><b><c>AVG</c> of an INTEGER or BIGINT:</b> its type.
/// <see cref="Default"/> makes it DOUBLE, as DuckDB does (the sum still kept exactly, in Int128,
/// and divided once, so it doesn't depend on row order; in a double, as DuckDB where its <c>long double</c> is one, see
/// AVG of a DECIMAL below). <see cref="Feldera"/> gives it the
/// argument's type, as Calcite does: the sum, kept in a wider integer so it cannot overflow,
/// divided by the count and truncated toward zero, so <c>AVG</c> of 1 and 2 is 1 and of
/// −1 and −2 is −1. (PostgreSQL's is NUMERIC, which neither dialect follows.) AVG of a
/// DOUBLE is the same in both, and AVG of a DECIMAL (below).</description></item>
/// <item><description><b><c>CAST(VARCHAR AS INTEGER / BIGINT)</c>:</b> what text is an integer.
/// <see cref="Default"/> parses any number and rounds it, as DuckDB does (<c>'12.5'</c> is 13).
/// <see cref="Feldera"/> trims surrounding whitespace and accepts only a sign and digits, as
/// Feldera's sqllib does, so <c>'12.5'</c> is an error (docs/design-data-errors.md). The resolver
/// stamps it on the cast (<c>ResolvedCast.StrictIntegerText</c>).</description></item>
/// <item><description><b>Three-argument <c>REGEXP_REPLACE</c>:</b> which matches it replaces and how it
/// reads the replacement. <see cref="Default"/> replaces the first match, with PostgreSQL's
/// <c>\1</c> references, as PostgreSQL and DuckDB do. <see cref="Feldera"/> replaces every match
/// with Rust's <c>$1</c> / <c>${name}</c> references, as Feldera's <c>regexp_replace3___</c> does.
/// The four-argument form, with flags, is PostgreSQL's in both. Decided 2026-12-10; the resolver
/// stamps it on the call (<c>ResolvedFunctionCall.Dialect</c>).</description></item>
/// <item><description><b><c>CAST(DOUBLE / REAL / BOOLEAN AS VARCHAR)</c>:</b> the text.
/// <see cref="Default"/> and <see cref="Feldera"/> write it as Feldera does (ryu: <c>0.00001</c>, <c>1e-6</c>,
/// <c>1e300</c>, <c>NaN</c>; <c>TRUE</c>); <see cref="DuckDb"/> as DuckDB does (fmt: <c>1e-05</c>,
/// <c>1e+300</c>, <c>nan</c>, an exponent from 10^16 and below 0.0001; <c>true</c>). The resolver
/// stamps it on the cast (<c>ResolvedCast.DuckDbText</c>).</description></item>
/// <item><description><b>Integers past BIGINT:</b> the type of an integer literal past BIGINT and of
/// <c>SUM</c> of an INTEGER or BIGINT. <see cref="DuckDb"/> makes both a HUGEINT
/// (<see cref="SqlHugeintType"/>), as DuckDB 2.0.1 does: <c>9223372036854775808</c> up to 2^127 − 1 is a
/// HUGEINT literal (<c>-9223372036854775808</c> a BIGINT), and the sum of two BIGINT maxima is
/// 18446744073709551614. <see cref="Default"/> and <see cref="Feldera"/> keep such a literal a
/// DECIMAL(38, 0) and the sum a BIGINT, which raises past 2^63. A HUGEINT sums into a HUGEINT in every
/// dialect. Decided with the user on 2026-12-19 (docs/design-hugeint.md); the resolver reads the dialect
/// where it types the literal and the SUM.</description></item>
/// <item><description><b><c>SUM</c> and <c>AVG</c> of a DECIMAL:</b> their types, values and errors. <see cref="Default"/>
/// and <see cref="Feldera"/> keep the argument's type, as Feldera does: <c>SUM</c> of a <c>DECIMAL(p, s)</c> is a
/// <c>DECIMAL(p, s)</c>, which raises past p digits (<c>The result does not fit NUMERIC(p,s).</c>), and <c>AVG</c> a
/// <c>DECIMAL(p, s)</c>, the quotient truncated to its scale. <see cref="DuckDb"/> follows DuckDB 2.0.1: <c>SUM</c> is a
/// <c>DECIMAL(38, s)</c>, which raises past 38 digits (<c>Overflow in SUM of DECIMAL: the result does not fit in
/// DECIMAL(38)</c>, and past the 128-bit range <c>Overflow in HUGEINT addition</c>), and <c>AVG</c> is a DOUBLE. DuckDB
/// computes that DOUBLE in one of two ways, which differ in the last digit for about one mean in eight (817.74,
/// 20.66 and 693.55 give 510.65 and 510.65000000000003), and DbspNet computes it the way DuckDB does for the query:
/// <list type="bullet">
/// <item><description>DuckDB's <c>avg</c> function divides the sum of the mantissas, which must be within the 128-bit
/// range, as the nearest DOUBLE, by the count times <c>10^s</c>, each a DOUBLE, their product rounded:
/// <c>double(Σ) / (double(n) · double(10^s))</c>. DuckDB computes these steps in C++'s <c>long double</c>, which is a
/// DOUBLE in its builds for Windows (MSVC) and macOS on arm64, so there its value is this one; on Linux it is wider
/// (x87's 64-bit mantissa on x86-64, IEEE quad's 113 bits on AArch64), and DuckDB's own value there can differ in the
/// last bit (its mean of 964851007360079.90968 and itself is 964851007360079.9 on Linux, 964851007360080 on Windows).
/// DbspNet computes the double's steps on every platform, so a program gives the same DOUBLEs wherever it runs and its
/// snapshots carry the same values from one platform to another; the AVG of an INTEGER, a BIGINT and a HUGEINT, which
/// DuckDB finalizes the same way, likewise (docs/design-hugeint.md, "AVG's last bit across platforms").</description></item>
/// <item><description>Where DuckDB's optimizer rewrites the <c>AVG</c> to <c>SUM(x) / COUNT(x)</c> (its
/// <c>AvgRewriteRule</c>), the sum is <c>SUM</c>'s <c>DECIMAL(38, s)</c>, with its checks, cast to the nearest DOUBLE and
/// divided by the count. It does so without GROUP BY; with GROUP BY where a <c>SUM(x)</c> or <c>COUNT(x)</c> of the same
/// argument is beside the <c>AVG</c> (in the SELECT list or HAVING), or where <c>x</c> is provably not NULL and a
/// <c>COUNT(*)</c>, or a <c>COUNT</c> or <c>AVG</c> of a provably non-NULL value, is. It never rewrites an <c>AVG</c>
/// written with <c>FILTER</c>, a window's or <c>list_avg</c>; one in a correlated subquery is grouped, as DuckDB groups it
/// by the outer values before it optimizes. A value is provably not NULL as DuckDB's <c>NotNullExpressionAnalyzer</c> proves
/// it on the plan its rewrite sees, its expressions rewritten first: a constant it folds to a value (<c>-0.1</c>,
/// <c>1 + 1</c>); a column that a NOT NULL table column reaches through projections, views, CTEs, comparison joins (an
/// equality or another comparison of the two sides; not a cross join with a WHERE, not a join on other conditions)
/// from a side the join keeps, an uncorrelated IN and NOT IN, and the joins of correlated subqueries whose delim join
/// DuckDB's planner removes; or a value a filter rejects NULL in: a comparison with it as one side after DuckDB moves a
/// cast onto a constant (<c>x &gt; 0.5</c> of a <c>DECIMAL(5,2)</c>, not <c>x &gt; 0.001</c>, <c>x &gt; 0.5e0</c> or
/// <c>CAST(x AS INTEGER) &gt; 0</c>; a cast written on the other side stays, so <c>x &gt; CAST(i AS DECIMAL(5,2))</c>
/// proves <c>x</c>, and one of another type family on <c>x</c>'s side, <c>CAST(x AS VARCHAR) &gt; '0'</c>, proves
/// nothing) or a negation onto it (<c>MoveUnaryMinusRule</c>: <c>-x &lt; 0</c>), <c>IS NOT NULL</c> (also <c>x IS DISTINCT
/// FROM NULL</c> of a column), a NOT of a comparison, an AND with such a conjunct, an OR of such disjuncts after DuckDB
/// drops its FALSE ones (and its NULL ones at the filter's root; so a NOT of an AND with a NULL), <c>cmp IS TRUE</c>,
/// <c>cmp IS FALSE</c> at the root (not a <c>COALESCE(cmp, false)</c> written) and <c>cmp = false</c>, a CASE whose WHENs
/// fold, <c>GREATEST(x, x)</c>, an inner join's condition on one side; not a BETWEEN, which DuckDB keeps whole; and a
/// cast that is <c>x</c> itself and DuckDB moves onto the constant makes the filter compare its operand, not <c>x</c>
/// (<c>CAST(y AS DECIMAL(38,2)) &gt; 1.00</c> proves <c>y</c>); at 38 digits a comparison's type narrows the digits
/// before the point and its cast does not move (<c>z &gt; 1.000</c> of a <c>DECIMAL(38,2)</c>), as DuckDB's comparison
/// type keeps the larger scale (<c>TryBindComparison</c>). A correlated EXISTS, IN, NOT EXISTS, NOT IN or scalar subquery DuckDB decorrelates with a delim join,
/// which its planner (<c>DelimJoinCTERewriter</c>, before the rewrite) removes unless the outer side has a selection (a
/// WHERE conjunct of the outer columns, which DuckDB pushes into it as DbspNet filters before it lifts, a filter of a
/// derived table or a view, an inner join's condition on one side, a filter of the outer columns over a select list's
/// subquery, which DuckDB pushes into it; not a CTE's, nor an equality of two columns) and the
/// subquery is a NOT EXISTS or NOT IN (with no other subquery's join below it unless that one is correlated by other
/// columns and this one by one equality) or has an aggregate over the outer values, or the subquery is correlated
/// other than by equalities of columns or is a count; a delim join it keeps is a materialized CTE, which the analyzer
/// reads nothing through, so the filters below it prove nothing, not even a NOT NULL column
/// (<c>SemiJoinPlan.DuckDbDelim</c>). The resolver decides it so (<c>Resolver.MarkDuckDbAverages</c>) and stamps it on the
/// call (<c>AggregateCall.SumOverCount</c>); the analysis never fails a query (what it cannot read it does not prove).
/// Shapes it does not follow (2026-12-21): an EXISTS or IN under an OR or a NOT, which DuckDB decorrelates without a
/// delim join where its correlation is an equality of columns and DbspNet always over the domain of the outer values
/// (no proof here, DuckDB's proof); a comparison of a DECIMAL column with an integer column it holds (<c>x &gt; k</c> of
/// a <c>DECIMAL(18,2)</c>), which DbspNet casts to <c>DECIMAL(38, 2)</c> and DuckDB keeps as it is (no proof here, DuckDB's
/// proof); a comparison with a column computed from a decimal literal (<c>x &gt; (SELECT 0.5)</c>, a joined <c>(SELECT 0.5
/// AS h)</c>), which DbspNet types <c>DECIMAL(38, 1)</c> and so casts <c>x</c> (no proof here, DuckDB's proof); an
/// <c>ORDER BY COUNT(*)</c>, whose count DuckDB's aggregate holds beside the <c>AVG</c>; the order in which DuckDB nests
/// several subqueries of one WHERE (as written) where DbspNet lifts the IN ones first, the EXISTS ones next and the
/// scalar ones last, and an uncorrelated subquery's cross product above a correlated one's delim join, above which
/// DuckDB keeps the WHERE's other conjuncts (<c>x &gt; 0 AND NOT EXISTS (…) AND i &gt; (SELECT MIN(j) FROM u)</c>: no proof
/// here, DuckDB's proof). An EXISTS in a select list counts as a NOT EXISTS above where it is correlated by one
/// equality, as DuckDB preserves its evidence side. DuckDB's planner pushes a filter of the outer columns above a select
/// list's subquery into the delim join's outer side before it decides whether to keep the join, so where it keeps it
/// anyway (a count, a selection already below) the filter proves nothing either (2026-12-21; it proved before). Still
/// not followed (the review of de325f2, 2026-12-21), each with the shape found: a CTE's filter beside a correlated
/// count or a subquery correlated other than by an equality (<c>WITH c AS (SELECT * FROM t WHERE x &gt; 0) … FROM c t
/// WHERE (SELECT COUNT(*) FROM u WHERE u.k = t.k) &gt;= 0</c>, and <c>i &gt;= (SELECT MAX(j + t.i) FROM u WHERE u.k =
/// t.k) - 100</c>: DuckDB's proof, none here); an IN or NOT IN in a select list whose mark a filter above reads
/// (<c>(s.i IN (SELECT …)) AS m … WHERE x &gt; 0 AND m IS NOT NULL</c>), a <c>NOT (s.i IN (SELECT …))</c> and a NOT IN
/// under an OR (<c>(s.i NOT IN (SELECT …) OR s.i &gt; 100) AND s.x &gt; 0</c>) beside a selection, whose mark DuckDB
/// preserves, so it keeps their delim joins (no proof there, a proof here).</description></item>
/// </list>
/// DuckDB also takes a nullable column of a table whose statistics show no NULL as not NULL, which depends on the data
/// and which DbspNet does not follow: a grouped <c>AVG</c> of such a column beside a <c>COUNT(*)</c>, or beside a
/// <c>COUNT</c> or <c>AVG</c> of another such value, can differ from DuckDB's in the last digit. Whether a <c>SUM</c> or
/// <c>AVG</c> raises depends only on its total, in any order of rows, as for BIGINT and HUGEINT sums
/// (docs/design-data-errors.md); DuckDB's running sum also raises where a partial sum leaves the 128-bit range though the
/// total is within it. Decided with the user on 2026-12-20; <c>list_sum</c> and <c>list_avg</c> follow
/// (docs/design-list-functions.md).</description></item>
/// <item><description><b><c>/</c>, <c>//</c> and <c>%</c>:</b> their types, values and errors. <see cref="Default"/> and
/// <see cref="Feldera"/> keep DbspNet's rules, PostgreSQL's, Calcite's and Feldera's: <c>/</c> of two integers is their
/// quotient in their common type, truncated toward zero (<c>7 / 2</c> is 3), of DECIMALs a DECIMAL by SQL Server's rules
/// (cut to its scale as above), <c>%</c> of DECIMALs of SQL Server's type; a zero divisor of an integer or a DECIMAL
/// raises <see cref="DivideByZeroException"/> and an integer's <c>MIN / -1</c> and <c>MIN % -1</c> an
/// <see cref="OverflowException"/>, with .NET's messages; <c>//</c> is refused. <see cref="DuckDb"/> follows DuckDB 2.0.1:
/// <list type="bullet">
/// <item><description><c>/</c> divides floating-point numbers, REALs where a REAL meets no DOUBLE and DOUBLEs otherwise,
/// an integer, HUGEINT or DECIMAL operand cast to that type (rounded once): <c>7 / 2</c> is 3.5, <c>1.5 / 0.5</c> the
/// DOUBLE 3, and a zero divisor gives ±Infinity or NaN.</description></item>
/// <item><description><c>//</c> of integers (INTEGER, BIGINT, HUGEINT) is their quotient in their common type, truncated
/// toward zero (<c>-7 // 2</c> is -3); of other numbers the quotient <c>/</c> gives, not its floor (<c>7.5 // 2</c> is
/// 3.75), but a zero divisor raises.</description></item>
/// <item><description><c>%</c> of integers is their remainder in their common type, of the dividend's sign; of a REAL or
/// a DOUBLE IEEE's (C's <c>fmod</c>, NaN by zero); of DECIMALs (an integer with them counting as 10 digits, a BIGINT as
/// 19, a HUGEINT as 38, a decimal literal as its digits as written, also inside <c>+</c>, <c>-</c>, <c>*</c>, <c>%</c>,
/// <c>COALESCE</c> and <c>CASE</c>) a <c>DECIMAL(w, s)</c>, s the larger scale and w the larger of s plus the most digits
/// before the point and the widest operand, exact; where w would pass 38, the remainder of the two as DOUBLEs. Where w
/// passes 38 only by DbspNet's own wider types (a literal in an expression DbspNet does not type as DuckDB, such as
/// <c>GREATEST(e, 0.5)</c>), the remainder stays exact as a <c>DECIMAL(38, s)</c>, wider than DuckDB's type. With an
/// untyped NULL it is a NULL of no type, as DuckDB folds it (an integer's <c>%</c> keeps its type).</description></item>
/// <item><description>A zero divisor of <c>//</c>, of <c>%</c> (but a REAL's or a DOUBLE's) and of an INTERVAL's
/// <c>/</c> raises <see cref="DivideByZeroException"/> with DuckDB's message, without its advice (DbspNet has neither
/// <c>TRY</c> nor <c>error_on_division_by_zero</c>): <c>Division by zero in expression (b // CAST(z AS BIGINT)).</c>,
/// the expression as DuckDB prints it bound (its implicit casts shown, a constant folded into its value, a column by its
/// name, <c>MOD(a, b)</c> as <c>mod(a, b)</c>). An integer's <c>MIN // -1</c> raises <see cref="OverflowException"/> <c>Overflow in division of MIN /
/// -1</c>; its <c>MIN % -1</c> is 0.</description></item>
/// </list>
/// <c>DIV_NULL</c>, Feldera's, keeps the other dialects' division in every dialect. DbspNet's TINYINT and SMALLINT are
/// INTEGERs, so their <c>//</c> and <c>%</c> are an INTEGER's (DuckDB's keep the narrow type and overflow there), and
/// the text in the error is close to DuckDB's, not always equal: DuckDB folds every constant expression and prints its
/// binder's view of the rest (a CASE, a subquery, an INTERVAL literal). Decided with the user on 2026-12-20; the
/// resolver types the operator by the dialect (<c>Resolver.ResolveDuckDbDivision</c>) and stamps DuckDB's rules on the
/// node (<c>ResolvedBinary.DuckDbDivision</c>).</description></item>
/// <item><description><b><c>+</c>, <c>-</c> and <c>*</c> of DECIMALs:</b> their types. <see cref="Default"/> and
/// <see cref="Feldera"/> follow SQL Server's rules: a result past 38 digits keeps 6 digits of scale, so a literal of more
/// than 6 decimals loses digits (<c>2.0 * 3.141592653589793</c> is 6.283185). <see cref="DuckDb"/> follows DuckDB 2.0.1
/// (<c>DecimalArithmeticResultType</c>, <c>DecimalMultiplyResultType</c>): a sum's scale is the larger, its width one
/// more than the larger scale plus the most digits before the point; a product's scale the sum of the scales, its width
/// the sum of the widths, cut to 18 where both operands have at most 18 digits and the scale is below 18; past 38 the
/// width is 38 and the scale kept (6.2831853071795860, a <c>DECIMAL(18,16)</c>). The operands are read as DuckDB types
/// them, a decimal literal by its digits (DbspNet's own type of one is <c>DECIMAL(38, s)</c>), so the type and the
/// overflow where a value does not fit it are DuckDB's; a product's scale past 38 is DuckDB's error. With an untyped
/// NULL the result is a NULL of no type. Found by Logicanet's corpus on 2026-12-20, where the cut scale changed a
/// <c>cos</c> of a product in the seventh digit (<c>TypeInference.DuckDbDecimalArithmetic</c>,
/// <c>Resolver.ResolveArithmetic</c>).</description></item>
/// <item><description><b>Types and values <c>hash</c> shows</b> (2026-12-21; docs/design-hugeint.md, "Types and values
/// that hash shows"): <see cref="DuckDb"/> follows DuckDB 2.0.1 where the others keep DbspNet's: <c>DATE - DATE</c> a
/// BIGINT of days (an INTERVAL DAY), <c>DATE ± INTEGER</c> a DATE (refused), <c>DATE ± INTERVAL</c> a TIMESTAMP (a
/// DATE); <c>DECIMAL</c> without precision a <c>DECIMAL(18,3)</c> (<c>DECIMAL(38,0)</c>); <c>length</c>, <c>strpos</c>
/// and <c>position</c> BIGINTs, <c>list_position</c> an INTEGER; <c>ROUND</c>, <c>FLOOR</c> and <c>CEIL</c> of a DECIMAL
/// in DuckDB's narrower types, of an integer <c>FLOOR</c> and <c>CEIL</c> DOUBLEs and <c>ROUND(x, -n)</c> rounded to
/// tens; <c>SIGN</c> an INTEGER for DuckDB's TINYINT; <c>EXTRACT(SECOND …)</c> a BIGINT of whole seconds; an integer
/// beside a DECIMAL in a common type counted by its digits (an INTEGER 10, a BIGINT 19); a LIST or a STRUCT cast to
/// VARCHAR as DuckDB writes it (refused). The resolver decides each by the types it gives and stamps ROUND's on the
/// call (<c>ResolvedFunctionCall.Dialect</c>).</description></item>
/// <item><description><b>From the review of d16a480</b> (2026-12-21; docs/design-hugeint.md): <see cref="DuckDb"/>
/// follows DuckDB 2.0.1 where the others keep DbspNet's: <c>TIMESTAMP - DATE</c> and <c>DATE - TIMESTAMP</c> an INTERVAL,
/// the DATE cast to a TIMESTAMP, and so in <c>datediff</c> and <c>date_diff</c> (refused), whose weeks are whole weeks of
/// days (Monday crossings); <c>ROUND</c>'s precision an INTEGER folded as DuckDB folds a constant (<c>1 + 1</c>; a literal
/// only), a BIGINT, a HUGEINT or a literal past INTEGER refused with DuckDB's binder error (read as an INTEGER); <c>ROUND</c>
/// of a DOUBLE or REAL as DuckDB rounds it (<c>ROUND(2.675, 2)</c> 2.67; .NET's 2.68), of a SMALLINT or TINYINT
/// (a cast to one) raising past that type (the INTEGER); DuckDB's messages for a cast to an integer that fails and for a
/// DATE past its day count; a STRUCT field written as an identifier keeps its case (folded, as every unquoted
/// identifier). Not followed, in any dialect: DuckDB computes an aggregate's argument written with <c>FILTER</c> for the
/// rows that reach its projection below the aggregate, after its pushdowns and after it drops the aggregates nobody
/// reads, so it may raise for a row the filter drops (<c>COUNT(i // z) FILTER (WHERE z &lt;&gt; 0)</c> where z is 0)
/// and in other shapes does not (<c>HAVING k &gt; 1</c>, the aggregate unread); DbspNet computes the argument only where
/// the filter holds and does not raise there (2026-12-21). In every dialect: <c>strlen</c>,
/// <c>char_length</c>, <c>character_length</c>, <c>instr</c>, <c>left</c>, <c>right</c>, <c>second</c> and
/// <c>date_diff</c>, DuckDB's functions, which DbspNet lacked; a ROUND of a DOUBLE or REAL to fewer than 0 or more than 15
/// digits no longer fails the step; and a cast over a group's keys and aggregates is checked as a row's
/// is.</description></item>
/// <item><description><b>From the review of de325f2</b> (2026-12-21; docs/design-hugeint.md, docs/design-nested-types.md):
/// <see cref="DuckDb"/> follows DuckDB 2.0.1 where the others keep DbspNet's: a set operation's column takes DuckDB's
/// common DECIMAL type whatever form its branches have (a SELECT DISTINCT, a <c>*</c>, VALUES, a derived table's or a
/// CTE's column, a join's, a nested set operation, an ORDER BY … LIMIT; a plain SELECT list only before); a CASE takes
/// its ELSE's STRUCT field names, as DuckDB's binder folds its type from the ELSE; an untyped NULL argument of
/// <c>ROUND</c>, <c>left</c>, <c>right</c>, <c>instr</c>, <c>strpos</c> and <c>position</c> as DuckDB binds it, so the
/// call is NULL (refused); a string literal as ROUND's precision cast to an INTEGER (refused); <c>5.e1</c> DuckDB's
/// 50.0 (5 and a field before); a cast DuckDB has no function for (an INTEGER to a DATE, a DATE to an INTEGER, a number
/// to a TIMESTAMP, which DbspNet builds in the others) refused when resolved with DuckDB's message, which DuckDB raises
/// only for a value that is not NULL, and under TRY_CAST a NULL; a <c>JOIN … USING</c>'s <c>SELECT *</c> in DuckDB's
/// order, the left side's columns with each USING column merged where the left side has it, then the right side's
/// others (the merged columns first). In every dialect: a cast DbspNet cannot build is refused when resolved, not when
/// compiled; and two plan nodes or aggregates are one only where their types are equal with every STRUCT field name
/// spelled alike (<see cref="SqlType.EqualsExactly"/>; a branch printed another's names). Not followed (documented):
/// DuckDB's optimizer shares expressions of one SELECT that differ only in a name's case; a UNION's branch keeps its own
/// names below the top in DuckDB; <c>t.*</c> and <c>t.k</c> of a USING join's other side, which DbspNet does not keep;
/// and an aggregate's argument written with <c>FILTER</c> (above).</description></item>
/// <item><description><b>Defaults that listing DuckDB's differences from upstream found</b> (issue #116, 2026-12-22;
/// <c>EndToEnd/DialectDefaultsDuckDbTests</c> against DuckDB 2.0.1):
/// <list type="bullet">
/// <item><description>The NULL order. DuckDB 2.0.1 sorts a NULL last in both directions (its <c>default_null_order</c> is
/// <c>NULLS_LAST</c>), so <see cref="DuckDb"/>'s collation, where the caller of <c>SqlProgram</c> passes none, is
/// <see cref="NullCollation.Last"/>; it was <see cref="NullCollation.High"/>, PostgreSQL's, which put a NULL first under
/// <c>DESC</c>. It decides every key written without <c>NULLS FIRST</c>/<c>LAST</c>: an <c>ORDER BY</c> (a TOP-K with
/// <c>LIMIT</c>), a window's <c>ORDER BY</c> (its ranks, offsets and frames, a <c>ROW_NUMBER</c> filter), an ordered
/// aggregate's (<c>LIST</c>, <c>STRING_AGG</c>). <c>list_sort</c> and the like sort NULLs last already, as DuckDB's;
/// <c>ARG_MIN</c>, <c>ARG_MAX</c> and the quantiles skip them. A collation passed wins; the other dialects keep
/// <see cref="NullCollation.High"/>.</description></item>
/// <item><description>Text beside a number. DuckDB 2.0.1 casts a VARCHAR to the number's type where an equality compares
/// them (its <c>TryBindComparison</c>: <c>=</c>, <c>&lt;&gt;</c>, <c>IS [NOT] DISTINCT FROM</c>, an <c>IN</c> list, and so
/// a simple CASE, a join's ON and a correlated subquery's equality), so <c>'01' = 1</c> and <c>'1.5' = 2</c> are true (the
/// text read as a cast reads it, rounded) and <c>'x' = 1</c> raises the cast's error; and a string literal (its
/// STRING_LITERAL) in any comparison, so <c>i &lt; '3'</c> and <c>i BETWEEN '1' AND '3'</c>. DbspNet refused both; under
/// <see cref="DuckDb"/> it now does the same (<c>TypeInference.EqualityComparableType</c>,
/// <c>TypeInference.TextLiteralAsNumber</c>). Numeric-string coercion (<c>SqlProgram</c>'s switch) is not DuckDB's: it
/// casts the text in every comparison and common type, where DuckDB refuses a VARCHAR that is no literal in an order
/// (<c>s &lt; i</c>), a BETWEEN, an IN subquery, a CASE's, a COALESCE's, GREATEST's, LEAST's and a list's values, VALUES
/// and arithmetic, and makes a set operation's column a VARCHAR (the number cast to text), so it stays off. Not followed:
/// a set operation of text and a number (DuckDB's VARCHAR) is still refused, so is a <c>JOIN … USING</c> of them (DuckDB
/// keeps one side's column as it is, and refuses FULL), NULLIF (DuckDB compares as <c>=</c> does: the common type NULLIF
/// computes again when compiled would be the other dialects'), a string literal in an IN subquery's probe and one among a
/// CASE's, a COALESCE's, GREATEST's, LEAST's or a list's values (DuckDB casts it to the number's type there; a set
/// operation keeps it VARCHAR). A decimal literal's type is DbspNet's <c>DECIMAL(38, s)</c> (above), so <c>s = 1.5</c>
/// casts <c>' 010 '</c> to 10.0 where DuckDB's <c>DECIMAL(2,1)</c> raises; a literal that is no number raises when a
/// row reaches it, where DuckDB folds it and raises when it binds. Other types DuckDB casts text to in an equality
/// (BOOLEAN, DATE, TIME, TIMESTAMP, INTERVAL) are not built.</description></item>
/// <item><description><c>FLOAT</c>. DuckDB 2.0.1's <c>FLOAT</c> is its 4-byte <c>FLOAT</c> (<c>typeof</c> says so; also
/// <c>FLOAT4</c> and <c>REAL</c>), so under <see cref="DuckDb"/> it is DbspNet's REAL; the parser read it as a DOUBLE
/// PRECISION, PostgreSQL's and Calcite's, which the other dialects keep. In every dialect <c>FLOAT4</c> is a REAL and
/// <c>FLOAT8</c> a DOUBLE PRECISION, and <c>FLOAT(p)</c> a REAL for p from 1 to 24 and a DOUBLE PRECISION from 25 to 53,
/// PostgreSQL's and DuckDB's rule, with their messages for another p (<c>precision for type float must be at least 1
/// bit</c>, <c>… must be less than 54 bits</c>); they were parse errors. <c>FLOAT4(p)</c>, <c>FLOAT8(p)</c> and
/// <c>DOUBLE(p)</c>, which DuckDB refuses, stay parse errors.</description></item>
/// </list></description></item>
/// <item><description><b><c>CAST(DECIMAL AS DOUBLE / REAL)</c>:</b> how the value is rounded.
/// <see cref="Default"/> gives the DOUBLE or REAL nearest the decimal's value, rounded once, as
/// PostgreSQL and DuckDB do. <see cref="Feldera"/> divides the mantissa, as a DOUBLE, by
/// 10^scale, and rounds that quotient again for a REAL, as Feldera's <c>fxp</c> does. They can
/// differ in the last bit: for a mantissa past 2^53, and for a REAL. The resolver stamps it on the cast
/// (<c>ResolvedCast.DecimalToFloatByDivision</c>).</description></item>
/// </list>
/// <para>The first two were found by the TPC-DI re-validation against Feldera (issue #6), AVG by
/// the sqllogictest gate, which runs under <see cref="Feldera"/>, and REGEXP_REPLACE beside the
/// DuckDB reference oracle. The ivm-bench models
/// are written against Feldera, so <c>DbspNetEngine</c> compiles with <see cref="Feldera"/>.
/// It sits beside <see cref="NullCollation"/> and numeric-string coercion, the other two
/// Feldera-compatibility switches.</para>
/// </remarks>
public enum SqlDialect
{
    /// <summary>DbspNet's long-standing behaviour: microsecond epoch casts, half-even decimal division,
    /// AVG of an integer as a DOUBLE, REGEXP_REPLACE of the first match, a DECIMAL cast to DOUBLE or
    /// REAL rounded once.</summary>
    Default,

    /// <summary>Feldera's (Calcite/sqllib) behaviour: millisecond epoch casts, toward-zero decimal division,
    /// AVG of an integer in the integer's type, REGEXP_REPLACE of every match, a DECIMAL cast to DOUBLE
    /// or REAL by dividing its mantissa.</summary>
    Feldera,

    /// <summary>DuckDB 2.0.1's behaviour, for programs whose results must be DuckDB's (Logicanet's): as
    /// <see cref="Default"/>, which follows DuckDB already, a DOUBLE, REAL or BOOLEAN cast to VARCHAR
    /// written as DuckDB writes it, an integer literal past BIGINT and SUM of an integer a HUGEINT, SUM of a
    /// DECIMAL(p, s) a DECIMAL(38, s), AVG of a DECIMAL a DOUBLE with DuckDB's digits, DuckDB's division:
    /// <c>/</c> a DOUBLE, <c>//</c> the integer quotient, <c>%</c> and a zero divisor as DuckDB's, a DECIMAL's
    /// <c>+</c>, <c>-</c> and <c>*</c> with DuckDB's types, and DuckDB's types of DATE arithmetic, of a DECIMAL without
    /// precision, of lengths, positions, ROUND, FLOOR, CEIL, SIGN and EXTRACT(SECOND), and the text of a LIST or a
    /// STRUCT, TIMESTAMP - DATE, ROUND's precision and rounding, cast messages, STRUCT field names as written, a set
    /// operation's common DECIMAL type, a CASE's STRUCT names, untyped NULL arguments and a JOIN USING's columns; NULLs
    /// last in both directions where neither the query nor the caller says otherwise; text cast to a number beside it in
    /// an equality, and a string literal in any comparison; and FLOAT a REAL.</summary>
    DuckDb,
}

/// <summary>
/// The <see cref="SqlDialect"/> in force while a program is resolved. The resolver
/// stamps it onto the nodes it affects (<c>ResolvedCast.NumericEpochMillis</c>,
/// <c>ResolvedCast.StrictIntegerText</c>, <c>ResolvedCast.DecimalToFloatByDivision</c>,
/// <c>ResolvedBinary.DecimalDivisionTowardZero</c>, <c>ResolvedBinary.DuckDbDivision</c>, <c>ResolvedFunctionCall.Dialect</c>,
/// <c>AggregateCall.Dialect</c>),
/// so both expression compilers and the aggregates read it from the plan and never from this thread-static.
/// </summary>
internal static class SqlDialectMode
{
    [ThreadStatic]
    private static SqlDialect _dialect;

    /// <summary>The active dialect; <see cref="SqlDialect.Default"/> on an unset thread.</summary>
    internal static SqlDialect Dialect
    {
        get => _dialect;
        set => _dialect = value;
    }

    internal static bool IsFeldera => _dialect == SqlDialect.Feldera;

    internal static bool IsDuckDb => _dialect == SqlDialect.DuckDb;
}
