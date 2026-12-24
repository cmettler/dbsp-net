// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Algebra;
using DbspNet.Core.Circuit;
using DbspNet.Core.Collections;
using DbspNet.Core.Operators.Stateful.Blocks;

namespace DbspNet.Core.Operators.Trampoline;

/// <summary>
/// What several readers take of one stream, each the rows with a number of its own and with a step of its own behind it, in one
/// pass (docs/design-trampoline.md, One lookup for all branches). As many filters would each look at every row.
/// </summary>
/// <remarks>Readers are added while the circuit is built, each before the operators that read what it takes.</remarks>
internal sealed class DispatchOp<TIn, TOut> : IOperator
    where TIn : notnull
    where TOut : class
{
    private readonly Stream<ZSet<TIn, Z64>> _input;
    private readonly Func<TIn, long?> _numberOf;
    private readonly RowWays _ways = new();
    private readonly List<(Func<TIn, TOut?> Step, int Output)> _steps = [];
    private readonly List<Stream<ZSet<TOut, Z64>>> _outputs = [];

    // Per output what is built in this tick, once there is something, and the size it had in the last.
    private readonly List<ZSetBuilder<TOut, Z64>?> _now = [];
    private readonly List<int> _sizes = [];

    public DispatchOp(Stream<ZSet<TIn, Z64>> input, Func<TIn, long?> numberOf)
    {
        _input = input;
        _numberOf = numberOf;
    }

    /// <summary>One more reader: for each number what <paramref name="arms"/> make of a row that has it, or null. No two have
    /// the same number.</summary>
    public Stream<ZSet<TOut, Z64>> Read(IEnumerable<(long Number, Func<TIn, TOut?> Step)> arms)
    {
        foreach (var (number, step) in arms)
        {
            _ways.Add(_steps.Count, number);
            _steps.Add((step, _outputs.Count));
        }

        var output = new Stream<ZSet<TOut, Z64>>(ZSet<TOut, Z64>.Empty);
        _outputs.Add(output);
        _now.Add(null);
        _sizes.Add(0);
        return output;
    }

    public void Step()
    {
        foreach (var (row, weight) in _input.Current)
        {
            foreach (var way in _ways.Of(_numberOf(row)))
            {
                var (step, to) = _steps[way];
                if (step(row) is { } given)
                {
                    (_now[to] ??= DeltaSpill.For<TOut, Z64>(_outputs[to].DeltaFormat, _sizes[to], _outputs.Count)).Add(given, weight);
                }
            }
        }

        for (var i = 0; i < _outputs.Count; i++)
        {
            var result = _now[i]?.Build() ?? ZSet<TOut, Z64>.Empty;
            _now[i] = null;
            _sizes[i] = result.Count;
            _outputs[i].SetCurrent(result);
        }
    }
}
