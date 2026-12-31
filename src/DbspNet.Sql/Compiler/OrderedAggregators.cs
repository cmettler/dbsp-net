// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;
using DbspNet.Sql.Expressions;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Sql.Compiler;

/// <summary>
/// The aggregates that choose or order rows by values: <c>ARG_MIN</c> / <c>ARG_MAX</c>
/// (<see cref="SqlArgMinMaxAggregator"/>) and <c>STRING_AGG</c> (<see cref="SqlStringAggAggregator"/>).
/// Each keeps per group the summed weight of every value it reads, in the order it needs them: a
/// value is in the group while its summed weight is positive. So the state is a function of the
/// weights summed per value (it does not depend on the other columns of the rows, nor on how the
/// group's updates were grouped into steps), <see cref="Compute"/> is the fold of the whole group,
/// and an update costs a logarithm per row plus, for the result, the first value (ARG) or all of them
/// (STRING_AGG, whose result is their concatenation).
/// </summary>
internal abstract class OrderedValuesAggregator : SqlAggregator
{
    /// <summary>The key a row is counted under, or null when the row is left out.</summary>
    protected abstract StructuralRow? KeyOf(StructuralRow row);

    protected abstract IComparer<StructuralRow> Order { get; }

    protected abstract object? Result(SortedDictionary<StructuralRow, long> weights);

    public override object? Compute(IMultiset<StructuralRow, Z64> rows)
    {
        var weights = new SortedDictionary<StructuralRow, long>(Order);
        Fold(weights, rows);
        return Result(weights);
    }

    public override object? Update(
        ref object? state,
        object? oldValue,
        ZSet<StructuralRow, Z64> delta,
        IMultiset<StructuralRow, Z64> after)
    {
        var weights = state as SortedDictionary<StructuralRow, long> ?? new SortedDictionary<StructuralRow, long>(Order);
        state = weights;
        Fold(weights, delta);
        return Result(weights);
    }

    private void Fold(SortedDictionary<StructuralRow, long> weights, IEnumerable<KeyValuePair<StructuralRow, Z64>> rows)
    {
        foreach (var (row, w) in rows)
        {
            if (KeyOf(row) is not { } key)
            {
                continue;
            }

            var sum = checked(weights.GetValueOrDefault(key) + w.Value);
            if (sum == 0)
            {
                weights.Remove(key);
            }
            else
            {
                weights[key] = sum;
            }
        }
    }

    /// <summary>One ORDER BY key: NULL where <paramref name="nullsFirst"/> says, values by SQL order.</summary>
    protected static int CompareKey(object? x, object? y, bool descending, bool nullsFirst)
    {
        if (x is null || y is null)
        {
            return x is null && y is null ? 0 : (x is null) == nullsFirst ? -1 : 1;
        }

        var c = SqlValueOrder.Compare(x, y);
        return descending ? -c : c;
    }
}

/// <summary>
/// <c>ARG_MIN(a, v)</c> / <c>ARG_MAX(a, v)</c>: the <c>a</c> of the least (greatest) <c>v</c> among the
/// rows where neither is NULL, as in DuckDB; of tied rows the least <c>a</c> (DuckDB takes the first it
/// reads, which an incremental engine cannot reproduce). NULL when there is no such row.
/// </summary>
internal sealed class SqlArgMinMaxAggregator(
    Func<StructuralRow, object?> argExtract,
    Func<StructuralRow, object?> valueExtract,
    bool wantMin,
    int? topN = null) : OrderedValuesAggregator
{
    private readonly ByValue _order = new(wantMin);

    protected override IComparer<StructuralRow> Order => _order;

    // [v, a]
    protected override StructuralRow? KeyOf(StructuralRow row) =>
        valueExtract(row) is { } v && argExtract(row) is { } a ? new StructuralRow([v, a]) : null;

    protected override object? Result(SortedDictionary<StructuralRow, long> weights)
    {
        if (topN is { } n)
        {
            // ARG_MIN(a, v, n): the a of the first n rows, a row as often as it occurs; NULL with none.
            var chosen = new List<object?>(n);
            foreach (var (key, w) in weights)
            {
                for (var k = 0L; k < w && chosen.Count < n; k++)
                {
                    chosen.Add(key[1]);
                }

                if (chosen.Count == n)
                {
                    break;
                }
            }

            return chosen.Count == 0 ? null : new StructuralRow(chosen.ToArray());
        }

        foreach (var (key, w) in weights)
        {
            if (w > 0)
            {
                return key[1];
            }
        }

        return null;
    }

    private sealed class ByValue(bool wantMin) : IComparer<StructuralRow>
    {
        public int Compare(StructuralRow? x, StructuralRow? y)
        {
            var c = SqlValueOrder.Compare(x![0]!, y![0]!);
            if (c != 0)
            {
                return wantMin ? c : -c;
            }

            return SqlValueOrder.Compare(x[1]!, y[1]!);
        }
    }
}

/// <summary>
/// <c>STRING_AGG(x, sep [ORDER BY …])</c>: the non-NULL values (text) joined by the separator, each as
/// often as its summed weight (once under <c>DISTINCT</c>), in the ORDER BY's order and then by value
/// (an unordered call by value: DuckDB takes the order it reads). NULL when there is no value.
/// </summary>
internal sealed class SqlStringAggAggregator : OrderedValuesAggregator
{
    private readonly Func<StructuralRow, object?> _valueExtract;
    private readonly Func<IReadOnlyList<object?>, object?>[] _keys;
    private readonly Utf8String _separator;
    private readonly bool _distinct;
    private readonly ByKeys _order;

    public SqlStringAggAggregator(Func<StructuralRow, object?> valueExtract, IReadOnlyList<SortKey> orderBy, string separator, bool distinct)
    {
        _valueExtract = valueExtract;
        _keys = orderBy.Select(k => ExpressionCompiler.CompileScalar(k.Expression)).ToArray();
        _separator = Utf8String.Of(separator);
        _distinct = distinct;
        _order = new ByKeys(orderBy.Select(k => (k.Descending, k.NullsFirst)).ToArray());
    }

    protected override IComparer<StructuralRow> Order => _order;

    // [keys…, value]
    protected override StructuralRow? KeyOf(StructuralRow row)
    {
        if (_valueExtract(row) is not { } value)
        {
            return null;
        }

        var cells = new object?[_keys.Length + 1];
        for (var i = 0; i < _keys.Length; i++)
        {
            cells[i] = _keys[i](row);
        }

        cells[^1] = value;
        return new StructuralRow(cells);
    }

    protected override object? Result(SortedDictionary<StructuralRow, long> weights)
    {
        var parts = new List<Utf8String>();
        foreach (var (key, w) in weights)
        {
            for (var n = 0L; n < (_distinct ? Math.Min(w, 1) : w); n++)
            {
                if (parts.Count > 0)
                {
                    parts.Add(_separator);
                }

                parts.Add((Utf8String)key[^1]!);
            }
        }

        return parts.Count == 0 ? null : Utf8String.Concat(parts.ToArray());
    }

    private sealed class ByKeys((bool Descending, bool NullsFirst)[] keys) : IComparer<StructuralRow>
    {
        public int Compare(StructuralRow? x, StructuralRow? y)
        {
            for (var i = 0; i < keys.Length; i++)
            {
                var c = CompareKey(x![i], y![i], keys[i].Descending, keys[i].NullsFirst);
                if (c != 0)
                {
                    return c;
                }
            }

            return SqlValueOrder.Compare(x![keys.Length]!, y![keys.Length]!);
        }
    }
}

/// <summary>
/// <c>LIST(x [ORDER BY …])</c> / <c>ARRAY_AGG</c>: the values as a list, NULLs included (DuckDB keeps them),
/// each as often as its summed weight (once under <c>DISTINCT</c>), in the ORDER BY's order and then by
/// value, NULL last (an unordered call by value: DuckDB takes the order it reads). NULL for no rows.
/// </summary>
internal sealed class SqlListAggAggregator : OrderedValuesAggregator
{
    private readonly Func<StructuralRow, object?> _valueExtract;
    private readonly Func<IReadOnlyList<object?>, object?>[] _keys;
    private readonly bool _distinct;
    private readonly ByKeys _order;

    public SqlListAggAggregator(Func<StructuralRow, object?> valueExtract, IReadOnlyList<SortKey> orderBy, bool distinct)
    {
        _valueExtract = valueExtract;
        _keys = orderBy.Select(k => ExpressionCompiler.CompileScalar(k.Expression)).ToArray();
        _distinct = distinct;
        _order = new ByKeys(orderBy.Select(k => (k.Descending, k.NullsFirst)).ToArray());
    }

    protected override IComparer<StructuralRow> Order => _order;

    // [keys…, value]; a NULL value is kept.
    protected override StructuralRow? KeyOf(StructuralRow row)
    {
        var cells = new object?[_keys.Length + 1];
        for (var i = 0; i < _keys.Length; i++)
        {
            cells[i] = _keys[i](row);
        }

        cells[^1] = _valueExtract(row);
        return new StructuralRow(cells);
    }

    protected override object? Result(SortedDictionary<StructuralRow, long> weights)
    {
        var items = new List<object?>();
        foreach (var (key, w) in weights)
        {
            var copies = _distinct ? Math.Min(w, 1) : w;
            for (var c = 0L; c < copies; c++)
            {
                items.Add(key[^1]);
            }
        }

        return items.Count == 0 && weights.Values.All(w => w <= 0) ? null : new StructuralRow(items.ToArray());
    }

    private sealed class ByKeys((bool Descending, bool NullsFirst)[] keys) : IComparer<StructuralRow>
    {
        public int Compare(StructuralRow? x, StructuralRow? y)
        {
            for (var k = 0; k < keys.Length; k++)
            {
                var c = CompareKey(x![k], y![k], keys[k].Descending, keys[k].NullsFirst);
                if (c != 0)
                {
                    return c;
                }
            }

            return CompareKey(x![keys.Length], y![keys.Length], descending: false, nullsFirst: false);
        }
    }
}
