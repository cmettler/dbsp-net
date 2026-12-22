// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Sql.Compiler;

/// <summary>
/// Extracts the Int64 ordering key from a monotone column value, for the
/// LATENESS frontier. Temporal types are integers under the hood
/// (<c>Timestamp</c>/<c>Time64</c> microseconds, <c>Date32</c> days), and
/// logical-time columns are integers directly — so a single frontier
/// representation serves every carrier.
/// </summary>
internal static class MonotoneKey
{
    /// <summary>
    /// The Int64 ordering key of <paramref name="value"/>. The value comes from
    /// a column the resolver has already constrained to be NOT NULL and of an
    /// integer or temporal type, so a null or unexpected type is a compiler bug.
    /// </summary>
    public static long Extract(object? value) => value switch
    {
        long l => l,
        int i => i,
        Timestamp ts => ts.Microseconds,
        Time64 t => t.Microseconds,
        Date32 d => d.Days,
        _ => throw new System.InvalidOperationException(
            $"LATENESS column value is not a monotone Int64 carrier: {value?.GetType().Name ?? "null"}"),
    };

    /// <summary>
    /// The Int64 order value of a window aggregate's ORDER BY key, whose frame arithmetic (RANGE bounds) runs in
    /// BIGINT: <see cref="Extract"/>'s, and a HUGEINT's own value when it fits a BIGINT. A HUGEINT past BIGINT is an
    /// <see cref="System.OverflowException"/>, a data error (docs/design-hugeint.md): the window orders by the
    /// key's value, which DuckDB holds whole.
    /// </summary>
    public static long WindowOrderValue(object value) => value is System.Int128 h
        ? h >= long.MinValue && h <= long.MaxValue
            ? (long)h
            : throw new System.OverflowException(
                $"window ORDER BY value {h} is past the BIGINT range the window frame is computed in")
        : Extract(value);
}
