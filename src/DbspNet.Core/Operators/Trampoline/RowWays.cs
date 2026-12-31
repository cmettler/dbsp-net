// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
namespace DbspNet.Core.Operators.Trampoline;

/// <summary>
/// Which ways a row goes on, of several: by a number that it has, as a <c>switch</c> does by its table, whatever the number of
/// ways (docs/design-trampoline.md, One lookup for all branches). A way is a number too: what it is, is its owner's.
/// </summary>
internal sealed class RowWays
{
    private readonly Dictionary<long, int[]> _ofNumber = [];
    private int[] _ofAll = [];

    /// <summary>The ways of a row with <paramref name="number"/>, or without one.</summary>
    public int[] Of(long? number) => number is { } n && _ofNumber.TryGetValue(n, out var ways) ? ways : _ofAll;

    /// <summary>One more <paramref name="way"/>: for the rows with <paramref name="number"/>, or, null, for all.</summary>
    public void Add(int way, long? number)
    {
        if (number is { } n)
        {
            _ofNumber[n] = [.. Of(n), way];
            return;
        }

        _ofAll = [.. _ofAll, way];
        foreach (var known in _ofNumber.Keys.ToArray())
        {
            _ofNumber[known] = [.. _ofNumber[known], way];
        }
    }
}
