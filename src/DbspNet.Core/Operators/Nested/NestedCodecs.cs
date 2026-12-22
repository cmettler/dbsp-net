// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Algebra;
using DbspNet.Core.Circuit;
using DbspNet.Core.Collections;
using DbspNet.Core.Operators.Stateful;

namespace DbspNet.Core.Operators.Nested;

/// <summary>
/// A row of a nested operator's trace as a snapshot holds it: the row, the inner iteration at
/// which it was updated, and its weight summed over every outer step so far.
/// </summary>
/// <typeparam name="T">The row type.</typeparam>
/// <param name="Row">The row.</param>
/// <param name="Iteration">The inner iteration of the update, from 0.</param>
/// <param name="Weight">The weight of the row's updates at that iteration, never zero.</param>
public readonly record struct NestedTimedRow<T>(T Row, int Iteration, Z64 Weight);

/// <summary>
/// An entry of a nested aggregate's trace as a snapshot holds it: a group key, a value of the
/// group, the inner iteration at which it was updated, and its weight summed over every outer step.
/// </summary>
/// <typeparam name="TKey">The group key type.</typeparam>
/// <typeparam name="TValue">The value type.</typeparam>
/// <param name="Key">The group key.</param>
/// <param name="Value">The value.</param>
/// <param name="Iteration">The inner iteration of the update, from 0.</param>
/// <param name="Weight">The weight of the value's updates at that iteration, never zero.</param>
public readonly record struct NestedTimedEntry<TKey, TValue>(TKey Key, TValue Value, int Iteration, Z64 Weight);

/// <summary>
/// Saves and loads the timed rows a nested join keeps of one input, or a nested distinct of its
/// input. A snapshot of a <see cref="NestedScope"/> needs one for every such trace.
/// </summary>
/// <typeparam name="T">The row type.</typeparam>
public interface INestedRowCodec<T>
    where T : notnull
{
    /// <summary>Write <paramref name="rows"/> to <paramref name="fileName"/>.</summary>
    ValueTask SaveAsync(
        ISnapshotWriter writer,
        string fileName,
        IReadOnlyList<NestedTimedRow<T>> rows,
        CancellationToken cancellationToken = default);

    /// <summary>Read back what <see cref="SaveAsync"/> wrote, in any order.</summary>
    ValueTask<IReadOnlyList<NestedTimedRow<T>>> LoadAsync(
        ISnapshotReader reader,
        string fileName,
        CancellationToken cancellationToken = default);

    /// <summary>Stable hash of the codec's schema (<see cref="ISnapshotable.SchemaFingerprint"/>).</summary>
    string SchemaFingerprint { get; }
}

/// <summary>
/// Saves and loads the timed entries a nested aggregate keeps of its input (key and value) or of
/// its output (key and output row).
/// </summary>
/// <typeparam name="TKey">The group key type.</typeparam>
/// <typeparam name="TValue">The value type.</typeparam>
public interface INestedKeyedCodec<TKey, TValue>
    where TKey : notnull
    where TValue : notnull
{
    /// <summary>Write <paramref name="entries"/> to <paramref name="fileName"/>.</summary>
    ValueTask SaveAsync(
        ISnapshotWriter writer,
        string fileName,
        IReadOnlyList<NestedTimedEntry<TKey, TValue>> entries,
        CancellationToken cancellationToken = default);

    /// <summary>Read back what <see cref="SaveAsync"/> wrote, in any order.</summary>
    ValueTask<IReadOnlyList<NestedTimedEntry<TKey, TValue>>> LoadAsync(
        ISnapshotReader reader,
        string fileName,
        CancellationToken cancellationToken = default);

    /// <summary>Stable hash of the codec's schemas (<see cref="ISnapshotable.SchemaFingerprint"/>).</summary>
    string SchemaFingerprint { get; }
}

/// <summary>
/// Nested codecs built on the trace codecs of the outer operators: the iteration travels inside
/// the stored row (in SQL, one more column), so the outer codec's format, files and checks apply
/// unchanged.
/// </summary>
public static class NestedCodecs
{
    /// <summary>
    /// Timed rows through a Z-set codec of <typeparamref name="TStored"/>: each row stored as
    /// <paramref name="attach"/>(row, iteration), read back with <paramref name="detach"/>.
    /// </summary>
    public static INestedRowCodec<T> Rows<T, TStored>(
        IZSetTraceCodec<TStored, Z64> codec,
        Func<T, int, TStored> attach,
        Func<TStored, (T Row, int Iteration)> detach)
        where T : notnull
        where TStored : notnull
    {
        ArgumentNullException.ThrowIfNull(codec);
        ArgumentNullException.ThrowIfNull(attach);
        ArgumentNullException.ThrowIfNull(detach);
        return new RowCodec<T, TStored>(codec, attach, detach);
    }

    /// <summary>
    /// Timed entries through an indexed Z-set codec keyed by <typeparamref name="TKey"/>: each
    /// value stored as <paramref name="attach"/>(value, iteration), read back with
    /// <paramref name="detach"/>.
    /// </summary>
    public static INestedKeyedCodec<TKey, TValue> Keyed<TKey, TValue, TStored>(
        IIndexedZSetTraceCodec<TKey, TStored, Z64> codec,
        Func<TValue, int, TStored> attach,
        Func<TStored, (TValue Value, int Iteration)> detach)
        where TKey : notnull
        where TValue : notnull
        where TStored : notnull
    {
        ArgumentNullException.ThrowIfNull(codec);
        ArgumentNullException.ThrowIfNull(attach);
        ArgumentNullException.ThrowIfNull(detach);
        return new KeyedCodec<TKey, TValue, TStored>(codec, attach, detach);
    }

    private sealed class RowCodec<T, TStored>(
        IZSetTraceCodec<TStored, Z64> codec,
        Func<T, int, TStored> attach,
        Func<TStored, (T Row, int Iteration)> detach) : INestedRowCodec<T>
        where T : notnull
        where TStored : notnull
    {
        public string SchemaFingerprint => codec.SchemaFingerprint;

        public ValueTask SaveAsync(
            ISnapshotWriter writer,
            string fileName,
            IReadOnlyList<NestedTimedRow<T>> rows,
            CancellationToken cancellationToken = default)
        {
            var stored = new ZSetBuilder<TStored, Z64>();
            foreach (var (row, iteration, weight) in rows)
            {
                stored.Add(attach(row, iteration), weight);
            }

            return codec.SaveAsync(writer, fileName, stored.Build(), cancellationToken);
        }

        public async ValueTask<IReadOnlyList<NestedTimedRow<T>>> LoadAsync(
            ISnapshotReader reader,
            string fileName,
            CancellationToken cancellationToken = default)
        {
            var stored = await codec.LoadAsync(reader, fileName, cancellationToken).ConfigureAwait(false);
            var rows = new List<NestedTimedRow<T>>(stored.Count);
            foreach (var (value, weight) in stored)
            {
                var (row, iteration) = detach(value);
                rows.Add(new NestedTimedRow<T>(row, iteration, weight));
            }

            return rows;
        }
    }

    private sealed class KeyedCodec<TKey, TValue, TStored>(
        IIndexedZSetTraceCodec<TKey, TStored, Z64> codec,
        Func<TValue, int, TStored> attach,
        Func<TStored, (TValue Value, int Iteration)> detach) : INestedKeyedCodec<TKey, TValue>
        where TKey : notnull
        where TValue : notnull
        where TStored : notnull
    {
        public string SchemaFingerprint => codec.SchemaFingerprint;

        public ValueTask SaveAsync(
            ISnapshotWriter writer,
            string fileName,
            IReadOnlyList<NestedTimedEntry<TKey, TValue>> entries,
            CancellationToken cancellationToken = default)
        {
            var stored = new IndexedZSetBuilder<TKey, TStored, Z64>();
            foreach (var (key, value, iteration, weight) in entries)
            {
                stored.Add(key, attach(value, iteration), weight);
            }

            return codec.SaveAsync(writer, fileName, stored.Build(), cancellationToken);
        }

        public async ValueTask<IReadOnlyList<NestedTimedEntry<TKey, TValue>>> LoadAsync(
            ISnapshotReader reader,
            string fileName,
            CancellationToken cancellationToken = default)
        {
            var stored = await codec.LoadAsync(reader, fileName, cancellationToken).ConfigureAwait(false);
            var entries = new List<NestedTimedEntry<TKey, TValue>>();
            foreach (var (key, group) in stored)
            {
                foreach (var (value, weight) in group)
                {
                    var (v, iteration) = detach(value);
                    entries.Add(new NestedTimedEntry<TKey, TValue>(key, v, iteration, weight));
                }
            }

            return entries;
        }
    }
}
