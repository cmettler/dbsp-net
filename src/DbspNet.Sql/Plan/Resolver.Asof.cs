// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Operators.Stateful;
using DbspNet.Sql.Optimizer;
using DbspNet.Sql.Parser.Ast;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Sql.Plan;

/// <summary>
/// ASOF joins (docs/design-asof-join.md): DuckDB's <c>ASOF [LEFT] JOIN … ON | USING</c> and Feldera's <c>LEFT ASOF
/// JOIN … MATCH_CONDITION(…) ON …</c>, both with DuckDB 2.0.1's semantics, to an <see cref="AsofJoinPlan"/>.
/// </summary>
public sealed partial class Resolver
{
    /// <summary>
    /// An ASOF join of <paramref name="left"/> and <paramref name="right"/>. Its ON (with a MATCH_CONDITION, one more
    /// conjunct) is read as DuckDB reads it (<c>plan_joinref.cpp</c>): an equality of an expression of each side is a
    /// key, <c>IS NOT DISTINCT FROM</c> a key where NULL matches NULL, the one <c>&lt;</c>, <c>&lt;=</c>, <c>&gt;</c> or
    /// <c>&gt;=</c> of an expression of each side the inequality; a conjunct of the right side alone filters the right,
    /// one of the left side alone (or a constant) filters the left under INNER and pads under LEFT, any other conjunct
    /// is a residual, which filters the candidates before the best is chosen. RIGHT and FULL ASOF are refused.
    /// </summary>
    private LogicalPlan ResolveAsofJoin(JoinClause join, IReadOnlyDictionary<string, CteRef> cteScope, OuterScope? outer)
    {
        if (join.Type is JoinType.RightOuter or JoinType.FullOuter)
        {
            throw new ResolveException(
                $"ASOF {(join.Type == JoinType.RightOuter ? "RIGHT" : "FULL")} JOIN is not supported: DbspNet maintains " +
                "INNER and LEFT ASOF joins");
        }

        if (LateralUnnest(join.Right) is not null)
        {
            throw new ResolveException("an ASOF join of UNNEST is not supported");
        }

        var left = ResolveFrom(join.Left, cteScope, outer);
        var right = ResolveFrom(join.Right, cteScope, outer);
        CheckNoDuplicateQualifiers(left.Schema, right.Schema);
        var leftCount = left.Schema.Count;

        if (join.UsingColumns is not null)
        {
            return ResolveAsofUsingJoin(join, left, right, leftCount);
        }

        var combined = left.Schema.Concat(right.Schema);
        var on = ResolveScalarExpression(join.OnCondition!, combined, outer: outer);
        EnsureBooleanCoercible(on, "JOIN ON");
        ResolvedExpression? match = null;
        if (join.MatchCondition is { } condition)
        {
            match = ResolveScalarExpression(condition, combined, outer: outer);
            if (AsofInequality(match, leftCount) is null)
            {
                throw new ResolveException("MATCH_CONDITION must compare an expression of each side with <, <=, > or >=");
            }
        }

        return BuildAsofJoin(left, right, join.Type, on, match);
    }

    /// <summary><c>ASOF JOIN … USING (c1, …, t)</c>: each column but the last an equality, the last <c>&gt;=</c>
    /// (DuckDB's <c>bind_joinref.cpp</c>), merged as a plain USING merges (the left copy). The right side has a time of
    /// its own, <c>r.t</c>, the matched row's; and a key of its own where the join pads it or compares it cast
    /// (<see cref="NameUsing"/>).</summary>
    private LogicalPlan ResolveAsofUsingJoin(JoinClause join, LogicalPlan left, LogicalPlan right, int leftCount)
    {
        // The parser refuses it (Calcite's grammar takes ON after a MATCH_CONDITION); a tree built otherwise must not
        // lose the condition.
        if (join.MatchCondition is not null)
        {
            throw new ResolveException("MATCH_CONDITION takes an ON, not a USING");
        }

        var usingLeftIdx = new List<int>();
        var usingRightCombinedIdx = new List<int>();
        var mergedTypes = new List<SqlType>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var conjuncts = new List<ResolvedExpression>();
        var columns = join.UsingColumns!;
        for (var i = 0; i < columns.Count; i++)
        {
            var col = columns[i];
            if (!seen.Add(col))
            {
                throw new ResolveException($"duplicate column '{col}' in JOIN USING");
            }

            var li = left.Schema.Resolve(null, col);
            var ri = right.Schema.Resolve(null, col);
            var lt = left.Schema[li].Type;
            var rt = right.Schema[ri].Type;
            var op = i == columns.Count - 1 ? BinaryOperator.GreaterEqual : BinaryOperator.Equal;
            conjuncts.Add(new ResolvedBinary(
                op,
                new ResolvedColumn(li, lt),
                new ResolvedColumn(leftCount + ri, rt),
                new SqlBooleanType(lt.Nullable || rt.Nullable)));
            usingLeftIdx.Add(li);
            usingRightCombinedIdx.Add(leftCount + ri);
            mergedTypes.Add(lt);
        }

        var (merged, ownKeys) = NameUsing(
            left.Schema, right.Schema, [.. usingLeftIdx.Zip(usingRightCombinedIdx, (l, r) => (l, r - leftCount))],
            (isLeft, k) => isLeft
                || (k < columns.Count - 1 && join.Type == JoinType.Inner
                    && SameTypeIgnoringNullable(mergedTypes[k], right.Schema[usingRightCombinedIdx[k] - leftCount].Type)));
        var joinPlan = BuildAsofJoin(left, right, join.Type, ExpressionRewriter.AndAll(conjuncts), match: null);
        return ProjectUsing(
            join.Type, joinPlan, columns, usingLeftIdx, usingRightCombinedIdx, mergedTypes, merged,
            [.. ownKeys.Select(o => ((o.Left ? 0 : leftCount) + o.Index, o.Name, o.Tables))],
            leftCount, leftCount, right.Schema.Count);
    }

    /// <summary>
    /// The ASOF join of <paramref name="left"/> and <paramref name="right"/> on <paramref name="on"/> (and
    /// <paramref name="match"/>, Feldera's MATCH_CONDITION), expressions over their columns side by side. The keys and
    /// the times are hoisted to columns of one type on each side, and stripped above, as <see cref="BuildJoin"/>
    /// hoists a join's computed keys.
    /// </summary>
    private static LogicalPlan BuildAsofJoin(
        LogicalPlan left, LogicalPlan right, JoinType type, ResolvedExpression on, ResolvedExpression? match)
    {
        var leftCount = left.Schema.Count;
        var conjuncts = SplitAnd(on).ToList();
        if (match is not null)
        {
            conjuncts.Add(match);
        }

        var leftFilters = new List<ResolvedExpression>();
        var rightFilters = new List<ResolvedExpression>();
        var gates = new List<ResolvedExpression>();
        var residuals = new List<ResolvedExpression>();
        var keys = new List<(ResolvedExpression Left, ResolvedExpression Right, bool NullSafe)>();
        (ResolvedExpression Left, ResolvedExpression Right, AsofComparison Comparison)? inequality = null;
        foreach (var conjunct in conjuncts)
        {
            if (conjunct is ResolvedLiteral { Value: true })
            {
                continue;
            }

            switch (SideOf(conjunct, leftCount))
            {
                case JoinSide.None:
                case JoinSide.Left:
                    (type == JoinType.Inner ? leftFilters : gates).Add(conjunct);
                    continue;
                case JoinSide.Right:
                    rightFilters.Add(ExpressionRewriter.ShiftColumnIndices(conjunct, -leftCount));
                    continue;
            }

            if (TryMatchNotDistinct(conjunct, leftCount) is { } nullSafe)
            {
                keys.Add((nullSafe.Left, nullSafe.Right, true));
            }
            else if (AsofEquality(conjunct, leftCount) is { } equality)
            {
                keys.Add((equality.Left, equality.Right, false));
            }
            else if (AsofInequality(conjunct, leftCount) is { } found)
            {
                if (inequality is not null)
                {
                    throw new ResolveException("Multiple ASOF JOIN inequalities");
                }

                inequality = found;
            }
            else
            {
                residuals.Add(conjunct);
            }
        }

        if (inequality is not { } ineq)
        {
            throw new ResolveException("Missing ASOF JOIN inequality");
        }

        // DuckDB's pushdowns (plan_joinref.cpp CanPushToLeftChild / CanPushToRightChild): they filter before the best
        // is chosen, as the conjuncts would.
        if (leftFilters.Count > 0)
        {
            left = new FilterPlan(left, ExpressionRewriter.AndAll(leftFilters));
        }

        if (rightFilters.Count > 0)
        {
            right = new FilterPlan(right, ExpressionRewriter.AndAll(rightFilters));
        }

        // Keys and times as columns of one type on each side: a DATE against a TIMESTAMP compares as TIMESTAMP,
        // an INTEGER key against a BIGINT one as BIGINT.
        var leftSynth = new List<ProjectionItem>();
        var rightSynth = new List<ProjectionItem>();
        var asofKeys = new List<AsofKey>(keys.Count);
        foreach (var (l, r, nullSafe) in keys)
        {
            var keyType = TypeInference.CommonComparableType(l.Type, r.Type);
            var li = HoistKeySide(l, keyType, left.Schema, leftSynth, "__jkl");
            var ri = HoistKeySide(r, keyType, right.Schema, rightSynth, "__jkr");
            asofKeys.Add(new AsofKey(li, ri, keyType, nullSafe));
        }

        var timeType = TypeInference.CommonComparableType(ineq.Left.Type, ineq.Right.Type);
        var leftTime = HoistKeySide(ineq.Left, timeType, left.Schema, leftSynth, "__atl");
        var rightTime = HoistKeySide(ineq.Right, timeType, right.Schema, rightSynth, "__atr");

        var joinLeft = WidenWithSynthKeys(left, leftSynth);
        var joinRight = WidenWithSynthKeys(right, rightSynth);

        // The residual reads the original sides side by side; widening the left shifts the right's columns.
        ResolvedExpression? residual = residuals.Count == 0 ? null : ExpressionRewriter.AndAll(residuals);
        if (residual is not null && leftSynth.Count > 0)
        {
            var remap = new int[leftCount + right.Schema.Count];
            for (var i = 0; i < remap.Length; i++)
            {
                remap[i] = i < leftCount ? i : i + leftSynth.Count;
            }

            residual = ExpressionRewriter.RemapColumnIndices(residual, remap);
        }

        var outputSchema = type == JoinType.Inner
            ? joinLeft.Schema.Concat(joinRight.Schema)
            : MakeSideNullable(joinLeft.Schema, joinRight.Schema, makeLeftNullable: false);
        var plan = new AsofJoinPlan(
            joinLeft,
            joinRight,
            type,
            asofKeys,
            leftTime,
            rightTime,
            timeType,
            ineq.Comparison,
            gates.Count == 0 ? null : ExpressionRewriter.AndAll(gates),
            residual,
            outputSchema);
        if (leftSynth.Count == 0 && rightSynth.Count == 0)
        {
            return plan;
        }

        var keep = new List<int>(leftCount + right.Schema.Count);
        for (var i = 0; i < leftCount; i++)
        {
            keep.Add(i);
        }

        var rightStart = leftCount + leftSynth.Count;
        for (var i = 0; i < right.Schema.Count; i++)
        {
            keep.Add(rightStart + i);
        }

        return ProjectColumns(plan, keep);
    }

    /// <summary>A comparison of an expression of each side: its operands, left side first, in per-side index space,
    /// and its operator as the left side sees it (flipped where the right side is written first).</summary>
    private static (ResolvedExpression Left, ResolvedExpression Right, BinaryOperator Operator)? CrossSideComparison(
        ResolvedExpression e, int leftCount)
    {
        if (e is not ResolvedBinary
            {
                Operator: BinaryOperator.Equal or BinaryOperator.Less or BinaryOperator.LessEqual
                    or BinaryOperator.Greater or BinaryOperator.GreaterEqual,
            } bin)
        {
            return null;
        }

        var ls = SideOf(bin.Left, leftCount);
        var rs = SideOf(bin.Right, leftCount);
        if (ls == JoinSide.Left && rs == JoinSide.Right)
        {
            return (bin.Left, ExpressionRewriter.ShiftColumnIndices(bin.Right, -leftCount), bin.Operator);
        }

        if (ls == JoinSide.Right && rs == JoinSide.Left)
        {
            var flipped = bin.Operator switch
            {
                BinaryOperator.Less => BinaryOperator.Greater,
                BinaryOperator.LessEqual => BinaryOperator.GreaterEqual,
                BinaryOperator.Greater => BinaryOperator.Less,
                BinaryOperator.GreaterEqual => BinaryOperator.LessEqual,
                var same => same,
            };
            return (bin.Right, ExpressionRewriter.ShiftColumnIndices(bin.Left, -leftCount), flipped);
        }

        return null;
    }

    private static (ResolvedExpression Left, ResolvedExpression Right)? AsofEquality(ResolvedExpression e, int leftCount) =>
        CrossSideComparison(e, leftCount) is { Operator: BinaryOperator.Equal } c ? (c.Left, c.Right) : null;

    private static (ResolvedExpression Left, ResolvedExpression Right, AsofComparison Comparison)? AsofInequality(
        ResolvedExpression e, int leftCount) =>
        CrossSideComparison(e, leftCount) is { } c && c.Operator != BinaryOperator.Equal
            ? (c.Left, c.Right, c.Operator switch
            {
                BinaryOperator.GreaterEqual => AsofComparison.GreaterEqual,
                BinaryOperator.Greater => AsofComparison.Greater,
                BinaryOperator.LessEqual => AsofComparison.LessEqual,
                _ => AsofComparison.Less,
            })
            : null;

    /// <summary>
    /// <c>a IS NOT DISTINCT FROM b</c> of an expression of each side, as the parser spells it
    /// (<c>Parser.BuildIsDistinctFrom</c>): <c>(a IS NULL AND b IS NULL) OR (a IS NOT NULL AND b IS NOT NULL AND
    /// a = b)</c>. Its equality's operands, left side first, in per-side index space. The equality must compare the
    /// operands the NULL tests test, in either order (each perhaps under the cast the resolver adds to compare them):
    /// <c>(l.k IS NULL AND r.k IS NULL) OR (l.k IS NOT NULL AND r.k IS NOT NULL AND l.id = r.v)</c> is no key but an
    /// ordinary conjunct, a residual.
    /// </summary>
    private static (ResolvedExpression Left, ResolvedExpression Right)? TryMatchNotDistinct(ResolvedExpression e, int leftCount)
    {
        if (e is not ResolvedBinary
            {
                Operator: BinaryOperator.Or,
                Left: ResolvedBinary
                {
                    Operator: BinaryOperator.And,
                    Left: ResolvedIsNull { Negated: false } aNull,
                    Right: ResolvedIsNull { Negated: false } bNull,
                },
                Right: ResolvedBinary
                {
                    Operator: BinaryOperator.And,
                    Left: ResolvedBinary
                    {
                        Operator: BinaryOperator.And,
                        Left: ResolvedIsNull { Negated: true } aPresent,
                        Right: ResolvedIsNull { Negated: true } bPresent,
                    },
                    Right: ResolvedBinary { Operator: BinaryOperator.Equal } equal,
                },
            })
        {
            return null;
        }

        if (aNull.Operand != aPresent.Operand || bNull.Operand != bPresent.Operand)
        {
            return null;
        }

        if (!(Tests(equal.Left, aNull.Operand) && Tests(equal.Right, bNull.Operand))
            && !(Tests(equal.Left, bNull.Operand) && Tests(equal.Right, aNull.Operand)))
        {
            return null;
        }

        var sides = (SideOf(aNull.Operand, leftCount), SideOf(bNull.Operand, leftCount));
        if (sides is not ((JoinSide.Left, JoinSide.Right) or (JoinSide.Right, JoinSide.Left)))
        {
            return null;
        }

        return AsofEquality(equal, leftCount);

        // An operand of the equality is the tested one, or a cast of it (NULL exactly where the tested one is).
        static bool Tests(ResolvedExpression compared, ResolvedExpression tested) =>
            compared == tested || (compared is ResolvedCast { Safe: false } cast && cast.Operand == tested);
    }
}
