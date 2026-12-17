// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Collections;
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;

namespace DbspNet.Core.Operators.Nested;

/// <summary>
/// A multiset changed in place: values whose weight cancels are dropped, the total weight is kept.
/// A nested aggregate's group as its cursor moves through the iterations, handed to the aggregator
/// as the post-update multiset.
/// </summary>
internal sealed class MutableMultiset<T> : IMultiset<T, Z64>
    where T : notnull
{
    private readonly Dictionary<T, Z64> _weights = [];
    private Z64 _total;

    public bool IsEmpty => _weights.Count == 0;

    public Z64 WeightOf(T key) => _weights.GetValueOrDefault(key);

    public Z64 SumWeights() => _total;

    public void Add(T value, Z64 weight)
    {
        var w = _weights.GetValueOrDefault(value) + weight;
        if (Z64.IsZero(w))
        {
            _weights.Remove(value);
        }
        else
        {
            _weights[value] = w;
        }

        _total += weight;
    }

    public IEnumerator<KeyValuePair<T, Z64>> GetEnumerator() => _weights.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
