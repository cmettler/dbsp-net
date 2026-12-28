// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Algebra;
using DbspNet.Core.Circuit;
using DbspNet.Core.Collections;
using DbspNet.Core.Operators.Stateful;
using DbspNet.Core.Operators.Stateful.Blocks;

namespace DbspNet.Core.Operators.Nested;

/// <summary>The value of a trace that is a set of keys: a nested distinct's rows, a nested semi-join's keys.</summary>
public readonly record struct NoValue;

/// <summary>
/// An entry of a nested operator's trace, as a snapshot holds it: a key, a value under it, the inner iteration at which it was
/// updated, and its weight summed over every outer step so far.
/// </summary>
/// <typeparam name="TKey">The key type.</typeparam>
/// <typeparam name="TValue">The value type.</typeparam>
/// <param name="Key">The key: a join's, a group's, or a distinct's whole row.</param>
/// <param name="Value">The value.</param>
/// <param name="Iteration">The inner iteration of the update, from 0.</param>
/// <param name="Weight">The weight of the value's updates at that iteration, never zero.</param>
public readonly record struct NestedTimedEntry<TKey, TValue>(TKey Key, TValue Value, int Iteration, Z64 Weight);

/// <summary>
/// Saves and loads the timed entries of one trace of a nested operator: a join's side (its rows by their key), a distinct's rows
/// (each a key without a value), an aggregate's input or output (by the group's key). A snapshot of a
/// <see cref="NestedScope"/> needs one for every such trace.
/// </summary>
/// <typeparam name="TKey">The key type.</typeparam>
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
    /// Timed entries through an indexed Z-set codec keyed by <typeparamref name="TKey"/>: each
    /// value stored as <paramref name="attach"/>(value, iteration), read back with
    /// <paramref name="detach"/>(key, stored).
    /// </summary>
    public static INestedKeyedCodec<TKey, TValue> Keyed<TKey, TValue, TStored>(
        IIndexedZSetTraceCodec<TKey, TStored, Z64> codec,
        Func<TValue, int, TStored> attach,
        Func<TKey, TStored, (TValue Value, int Iteration)> detach)
        where TKey : notnull
        where TValue : notnull
        where TStored : notnull
    {
        ArgumentNullException.ThrowIfNull(codec);
        ArgumentNullException.ThrowIfNull(attach);
        ArgumentNullException.ThrowIfNull(detach);
        return new KeyedCodec<TKey, TValue, TStored>(codec, attach, detach);
    }

    /// <summary>A trace that holds its keys as its values too (the right side of a semi-join), saved by what saves the keys.</summary>
    internal static INestedKeyedCodec<TKey, TKey> KeysAsValues<TKey>(INestedKeyedCodec<TKey, NoValue> keys)
        where TKey : notnull =>
        new KeyCodec<TKey>(keys);

    private sealed class KeyCodec<TKey>(INestedKeyedCodec<TKey, NoValue> keys) : INestedKeyedCodec<TKey, TKey>, INestedBlockCodec
        where TKey : notnull
    {
        public string SchemaFingerprint => keys.SchemaFingerprint;

        public IBlockedTraceCodec? Blocks => (keys as INestedBlockCodec)?.Blocks;

        public ValueTask SaveAsync(
            ISnapshotWriter writer,
            string fileName,
            IReadOnlyList<NestedTimedEntry<TKey, TKey>> entries,
            CancellationToken cancellationToken = default) =>
            keys.SaveAsync(
                writer, fileName, [.. entries.Select(e => new NestedTimedEntry<TKey, NoValue>(e.Key, default, e.Iteration, e.Weight))], cancellationToken);

        public async ValueTask<IReadOnlyList<NestedTimedEntry<TKey, TKey>>> LoadAsync(
            ISnapshotReader reader,
            string fileName,
            CancellationToken cancellationToken = default)
        {
            var entries = await keys.LoadAsync(reader, fileName, cancellationToken).ConfigureAwait(false);
            return [.. entries.Select(e => new NestedTimedEntry<TKey, TKey>(e.Key, e.Key, e.Iteration, e.Weight))];
        }
    }

    private sealed class KeyedCodec<TKey, TValue, TStored>(
        IIndexedZSetTraceCodec<TKey, TStored, Z64> codec,
        Func<TValue, int, TStored> attach,
        Func<TKey, TStored, (TValue Value, int Iteration)> detach) : INestedKeyedCodec<TKey, TValue>, INestedBlockCodec
        where TKey : notnull
        where TValue : notnull
        where TStored : notnull
    {
        public string SchemaFingerprint => codec.SchemaFingerprint;

        public IBlockedTraceCodec? Blocks => codec as IBlockedTraceCodec;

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
                    var (v, iteration) = detach(key, value);
                    entries.Add(new NestedTimedEntry<TKey, TValue>(key, v, iteration, weight));
                }
            }

            return entries;
        }
    }
}
