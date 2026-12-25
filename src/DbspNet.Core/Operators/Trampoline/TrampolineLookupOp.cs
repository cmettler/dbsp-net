// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Runtime.ExceptionServices;
using DbspNet.Core.Algebra;
using DbspNet.Core.Circuit;
using DbspNet.Core.Collections;
using DbspNet.Core.Operators.Stateful;
using DbspNet.Core.Operators.Stateful.Blocks;

namespace DbspNet.Core.Operators.Trampoline;

/// <summary>What a lookup gives for a row: a row for each entry of the table that matches it, or, if none does, one for that.
/// Who reads it does so along ways, by numbers from 0, and each makes something of its own of what is found; null where a filter
/// drops it.</summary>
internal interface ITrampolineLookup<TKey, TRow, TEntry, TOut>
    where TOut : class
{
    /// <summary>The ways that what is found for <paramref name="row"/> goes: the same instance for all rows that go them.</summary>
    int[] WaysOf(TRow row);

    /// <summary>Whether <paramref name="entry"/>, which is under the row's key, matches it.</summary>
    bool Matches(TRow row, TEntry entry);

    /// <summary>What <paramref name="row"/> gives, on a <paramref name="way"/> of its, for an entry that matches.</summary>
    TOut? Found(int way, TRow row, TEntry entry);

    /// <summary>What it gives there when none does.</summary>
    TOut? NotFound(int way, TRow row);

    /// <summary>Whether <paramref name="error"/> comes of the values looked at, so that it is none if they never meet.</summary>
    bool IsOfTheData(Exception error);
}

/// <summary>
/// A lookup in a trampoline without rounds (docs/design-trampoline.md, Lookups): what each row in flight finds in a table under
/// its key, or that it finds nothing. An outer join and a scalar subquery are lookups.
/// </summary>
/// <remarks>
/// <para>
/// While the table stands still, a lookup treats the rows one by one, as the linear mode asks. When it changes, what a row
/// gives may become less and more at once: the first entry for a key takes back what the row gave for having found nothing. That
/// is no matter of which part of the change is fed when, as it is for a join; so the operator has the change whole, and knows
/// the step's phases. With <c>old</c> and <c>new</c> what a row gives before and after, it takes back <c>old - min(old, new)</c> in the
/// first and adds <c>new - min(old, new)</c> in the second, and a row that arrives between gives <c>min(old, new)</c>. What is
/// the same before and after is not touched, also if it comes of another entry. Both parts are worked out in the first phase, and the
/// second waits.
/// </para>
/// <para>
/// Each reader compares for itself, what it makes of a row before and after: a change that one of them does not see is none for it,
/// though others see it. So each has an output of its own.
/// </para>
/// <para>
/// State: the rows and the table, each by the key, as a join has them. What is held from phase to phase is empty between steps, so it
/// is in no checkpoint.
/// </para>
/// </remarks>
internal sealed class TrampolineLookupOp<TKey, TRow, TEntry, TOut> : IOperator, ISnapshotable, IIntrospectable
    where TKey : notnull
    where TRow : notnull
    where TEntry : notnull
    where TOut : class
{
    private const string RowsFile = "left.arrows";
    private const string TableFile = "right.arrows";

    private readonly Stream<IndexedZSet<TKey, TRow, Z64>> _rowsIn;
    private readonly Stream<IndexedZSet<TKey, TEntry, Z64>> _tableIn;
    private readonly ITrampolineLookup<TKey, TRow, TEntry, TOut> _lookup;
    private readonly TrampolinePhase _phase;
    private readonly IGroupTrace<TKey, TRow, Z64> _rows;
    private readonly IGroupTrace<TKey, TEntry, Z64> _table;
    private readonly IIndexedZSetTraceCodec<TKey, TRow, Z64>? _rowsCodec;
    private readonly IIndexedZSetTraceCodec<TKey, TEntry, Z64>? _tableCodec;
    private readonly NetRows _difference = new();

    // Where each way leads, and per output what it gives in this tick, once there is something, and the size of that in the last.
    private readonly List<int> _outputOf = [];
    private readonly List<Output> _outputs = [];

    // During the first phase of a step in which the table changes: the change, which is not yet in the table, what the rows that
    // are here will give more, and the keys at which an error may be one of a row that is about to go.
    private readonly HashSet<TKey> _unsure = [];

    // The entry that last matched a row of the key at hand (AnyOtherMatches), by the ways the row goes: rows that go others may have
    // to satisfy another condition.
    private readonly Dictionary<int[], TEntry> _matched = new(ReferenceEqualityComparer.Instance);

    // What the row at hand meets (Meet).
    private readonly List<(TEntry Entry, long Times)> _met = [];
    private IndexedZSet<TKey, TEntry, Z64> _change = IndexedZSet<TKey, TEntry, Z64>.Empty;

    public TrampolineLookupOp(
        Stream<IndexedZSet<TKey, TRow, Z64>> rowsIn,
        Stream<IndexedZSet<TKey, TEntry, Z64>> tableIn,
        ITrampolineLookup<TKey, TRow, TEntry, TOut> lookup,
        TrampolinePhase phase,
        IGroupTrace<TKey, TRow, Z64> rows,
        IGroupTrace<TKey, TEntry, Z64> table,
        IIndexedZSetTraceCodec<TKey, TRow, Z64>? rowsCodec,
        IIndexedZSetTraceCodec<TKey, TEntry, Z64>? tableCodec)
    {
        _rowsIn = rowsIn;
        _tableIn = tableIn;
        _lookup = lookup;
        _phase = phase;
        _rows = rows;
        _table = table;
        _rowsCodec = rowsCodec;
        _tableCodec = tableCodec;
    }

    /// <summary>One more reader: <paramref name="ways"/> more, which lead to one output. Added while the circuit is built, before the
    /// operators that read it.</summary>
    public Stream<ZSet<TOut, Z64>> Read(int ways)
    {
        for (var i = 0; i < ways; i++)
        {
            _outputOf.Add(_outputs.Count);
        }

        _outputs.Add(new Output());
        return _outputs[^1].Stream;
    }

    /// <summary>Whether both traces are held as blocks.</summary>
    internal bool IsBlocked => _rows is BlockedGroupTrace && _table is BlockedGroupTrace;

    public void Step()
    {
        var rows = _rowsIn.Current;
        var change = _tableIn.Current;
        var isDown = _phase.Now == TrampolineFeed.Down;
        if (!change.IsEmpty)
        {
            if (!isDown || !_change.IsEmpty)
            {
                throw new InvalidOperationException("internal: a lookup's table changes once in a step, and in its first phase");
            }

            _change = change;
        }

        var isSecond = !isDown && !_change.IsEmpty;
        if (rows.IsEmpty && change.IsEmpty && !isSecond)
        {
            _rows.Idle();
            _table.Idle();
            Give();
            return;
        }

        if (isSecond)
        {
            CheckUnsure();
            _table.Integrate(_change);
            _change = IndexedZSet<TKey, TEntry, Z64>.Empty;
            foreach (var output in _outputs)
            {
                (output.Now, output.Later) = (output.Later, null);
            }
        }
        else
        {
            foreach (var (key, entries) in change)
            {
                Revise(key, entries);
            }
        }

        foreach (var (key, group) in rows)
        {
            Look(key, group);
        }

        Give();
        _rows.Integrate(rows);
        if (!isSecond)
        {
            _table.Idle();
        }
    }

    private void Give()
    {
        foreach (var output in _outputs)
        {
            var result = output.Now?.Build() ?? ZSet<TOut, Z64>.Empty;
            (output.Now, output.Size) = (null, result.Count);
            output.Stream.SetCurrent(result);
        }
    }

    private ZSetBuilder<TOut, Z64> Now(int way)
    {
        var output = _outputs[_outputOf[way]];
        return output.Now ??= DeltaSpill.For<TOut, Z64>(output.Stream.DeltaFormat, output.Size, _outputs.Count);
    }

    private ZSetBuilder<TOut, Z64> Later(int way)
    {
        var output = _outputs[_outputOf[way]];
        return output.Later ??= DeltaSpill.For<TOut, Z64>(output.Stream.DeltaFormat, 0, _outputs.Count);
    }

    // What the rows that are here give less and will give more, now that the entries of their key change. A row that went in an
    // earlier step may still be there twice, once taken back; both give the same, also if that is an error.
    private void Revise(TKey key, ZSet<TEntry, Z64> change)
    {
        ZSet<TEntry, Z64>? old = null;
        _matched.Clear();
        foreach (var (row, weight) in _rows.EntriesFor(key))
        {
            old ??= _table.GroupFor(key);
            Split(key, row, weight, _lookup.WaysOf(row), old, change);
        }
    }

    private void Split(TKey key, TRow row, Z64 weight, int[] ways, ZSet<TEntry, Z64> old, ZSet<TEntry, Z64> change)
    {
        var (none, error) = Meet(row, ways, old, change);
        foreach (var way in ways)
        {
            error = Compare(way, row, none) ?? error;
            foreach (var (given, difference) in _difference.Rows)
            {
                if (difference != 0)
                {
                    (difference < 0 ? Now(way) : Later(way)).AddProduct(given, weight, new Z64(difference));
                }
            }
        }

        if (error is not null)
        {
            _unsure.Add(key);
        }
    }

    // A row that made an error with what is new and is still here makes it now.
    private void CheckUnsure()
    {
        foreach (var key in _unsure)
        {
            var (old, change) = (_table.GroupFor(key), _change.GroupFor(key));
            _matched.Clear();
            Dictionary<TRow, (Int128 Weight, Exception Error)>? errors = null;
            foreach (var (row, weight) in _rows.EntriesFor(key))
            {
                var ways = _lookup.WaysOf(row);
                var (none, error) = Meet(row, ways, old, change);
                foreach (var way in ways)
                {
                    error ??= Compare(way, row, none);
                }

                if (error is not null)
                {
                    errors ??= [];
                    errors[row] = errors.TryGetValue(row, out var held) ? (held.Weight + weight.Value, held.Error) : (weight.Value, error);
                }
            }

            foreach (var (weight, error) in errors?.Values ?? Enumerable.Empty<(Int128, Exception)>())
            {
                if (weight != 0)
                {
                    ExceptionDispatchInfo.Throw(error);
                }
            }
        }

        _unsure.Clear();
    }

    // What rows that arrive give. While the table's change is held, that is what they give before it and after.
    private void Look(TKey key, ZSet<TRow, Z64> rows)
    {
        var entries = _table.GroupFor(key);
        var change = _change.IsEmpty ? ZSet<TEntry, Z64>.Empty : _change.GroupFor(key);
        _matched.Clear();
        foreach (var (row, weight) in rows)
        {
            var ways = _lookup.WaysOf(row);
            var isFound = false;
            foreach (var (entry, times) in entries)
            {
                if (_lookup.Matches(row, entry))
                {
                    isFound = true;
                    foreach (var way in ways)
                    {
                        if (_lookup.Found(way, row, entry) is { } found)
                        {
                            Now(way).AddProduct(found, weight, times);
                        }
                    }
                }
            }

            if (!isFound)
            {
                foreach (var way in ways)
                {
                    if (_lookup.NotFound(way, row) is { } notFound)
                    {
                        Now(way).Add(notFound, weight);
                    }
                }
            }

            if (!change.IsEmpty)
            {
                Split(key, row, weight, ways, entries, change);
            }
        }
    }

    // What a row meets on any way: _met, the entries that match it, of those that change; how much more often than over `old` it finds
    // none over `old` + `change`; and an error that it makes with what is new. The row may be about to go and never meet it, so then it
    // is taken to give as little as it can: nothing for that entry, and nothing for having found none.
    private (int None, Exception? Error) Meet(TRow row, int[] ways, ZSet<TEntry, Z64> old, ZSet<TEntry, Z64> change)
    {
        Exception? error = null;
        _met.Clear();
        var (was, isFound) = (false, false);
        foreach (var (entry, times) in change)
        {
            try
            {
                if (_lookup.Matches(row, entry))
                {
                    var before = old.WeightOf(entry);
                    was |= before.Value != 0;
                    isFound |= (before + times).Value != 0;
                    _met.Add((entry, times.Value));
                }
            }
            catch (Exception e) when (_lookup.IsOfTheData(e))
            {
                error ??= e;
                isFound = true;
            }
        }

        // Only if these say something else after than before do the others matter: with one that matches, a row has found something
        // all the time.
        if (was == isFound)
        {
            return (0, error);
        }

        try
        {
            return (AnyOtherMatches(row, ways, old, change) ? 0 : isFound ? -1 : 1, error);
        }
        catch (Exception e) when (_lookup.IsOfTheData(e))
        {
            return (0, error ?? e);
        }
    }

    // _difference: what the row gives on a way over `old` + `change` less what it gives over `old`, by what it meets there; and an error
    // that it makes of it, which gives nothing.
    private Exception? Compare(int way, TRow row, int none)
    {
        Exception? error = null;
        _difference.Clear();
        for (var i = none == 0 ? 0 : -1; i < _met.Count; i++)
        {
            try
            {
                var (given, times) = i < 0 ? (_lookup.NotFound(way, row), none) : (_lookup.Found(way, row, _met[i].Entry), _met[i].Times);
                if (given is not null)
                {
                    _difference.Add(given, times);
                }
            }
            catch (Exception e) when (_lookup.IsOfTheData(e))
            {
                error ??= e;
            }
        }

        return error;
    }

    // Whether an entry of `old` that `change` leaves as it is matches the row. Often it is the one that matched the row before.
    private bool AnyOtherMatches(TRow row, int[] ways, ZSet<TEntry, Z64> old, ZSet<TEntry, Z64> change)
    {
        if (_matched.TryGetValue(ways, out var last) && _lookup.Matches(row, last))
        {
            return true;
        }

        foreach (var (entry, _) in old)
        {
            if (_lookup.Matches(row, entry) && change.WeightOf(entry).Value == 0)
            {
                _matched[ways] = entry;
                return true;
            }
        }

        return false;
    }

    // ---- Checkpoints ----

    public string SchemaFingerprint => $"left={_rowsCodec?.SchemaFingerprint ?? ""};right={_tableCodec?.SchemaFingerprint ?? ""}";

    public async ValueTask SaveAsync(ISnapshotWriter writer, CancellationToken cancellationToken = default)
    {
        var (rows, table) = Codecs();
        await _rows.SaveAsync(rows, writer, RowsFile, cancellationToken).ConfigureAwait(false);
        await _table.SaveAsync(table, writer, TableFile, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask LoadAsync(ISnapshotReader reader, CancellationToken cancellationToken = default)
    {
        var (rows, table) = Codecs();
        await _rows.LoadAsync(rows, reader, RowsFile, cancellationToken).ConfigureAwait(false);
        await _table.LoadAsync(table, reader, TableFile, cancellationToken).ConfigureAwait(false);
    }

    private (IIndexedZSetTraceCodec<TKey, TRow, Z64> Rows, IIndexedZSetTraceCodec<TKey, TEntry, Z64> Table) Codecs() =>
        _rowsCodec is { } rows && _tableCodec is { } table
            ? (rows, table)
            : throw new NotSupportedException("a trampoline's lookup was built without snapshot codecs");

    // ---- Introspection ----

    public string MetricName => "TrampolineLookup";

    public long RetainedRows => _rows.GroupCount + _table.GroupCount;

    public MemoryEstimate Memory => _rows.Memory + _table.Memory;

    public long LastOutputRows => _outputs.Sum(o => (long)o.Stream.LastCount);

    public long? GcFrontier => null;

    public long GcDroppedTotal => 0;

    private sealed class Output
    {
        public Stream<ZSet<TOut, Z64>> Stream { get; } = new(ZSet<TOut, Z64>.Empty);

        /// <summary>What the tick gives, and, during a step's first phase, what the second will.</summary>
        public ZSetBuilder<TOut, Z64>? Now { get; set; }

        public ZSetBuilder<TOut, Z64>? Later { get; set; }

        public int Size { get; set; }
    }

    /// <summary>A few rows and how often each is there, summed. Mostly there are two, so they are compared, not hashed.</summary>
    private sealed class NetRows
    {
        private const int Compared = 8;
        private readonly List<(TOut Row, long Weight)> _rows = [];
        private readonly Dictionary<TOut, int> _index = [];

        /// <summary>The rows, also those that have summed to nothing.</summary>
        public List<(TOut Row, long Weight)> Rows => _rows;

        public void Clear()
        {
            _rows.Clear();
            _index.Clear();
        }

        public void Add(TOut row, long weight)
        {
            var at = IndexOf(row);
            if (at < 0)
            {
                if (_index.Count > 0)
                {
                    _index.Add(row, _rows.Count);
                }

                _rows.Add((row, weight));
            }
            else
            {
                _rows[at] = (row, checked(_rows[at].Weight + weight));
            }
        }

        private int IndexOf(TOut row)
        {
            if (_rows.Count <= Compared)
            {
                for (var i = 0; i < _rows.Count; i++)
                {
                    if (_rows[i].Row.Equals(row))
                    {
                        return i;
                    }
                }

                return -1;
            }

            if (_index.Count == 0)
            {
                for (var i = 0; i < _rows.Count; i++)
                {
                    _index.Add(_rows[i].Row, i);
                }
            }

            return _index.TryGetValue(row, out var at) ? at : -1;
        }
    }
}
