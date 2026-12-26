// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using DbspNet.Core.Algebra;
using DbspNet.Core.Operators.Trampoline;

namespace DbspNet.Core.Operators.Stateful;

/// <summary>
/// The data errors a join's residual raised in one step, held until the step's pairs are summed.
/// <para>
/// An incremental join evaluates its residual on every pair its terms form (<c>dL ⋈ R'</c> and
/// <c>L ⋈ dR</c>), and some of those pairs exist in neither the old state nor the new one: a left
/// row deleted in the tick paired with a right row inserted in it appears once at +1 and once at
/// -1. A residual that fails on such a pair (an INTEGER overflow, a bad cast) must not fail the
/// step, since the view, and a from-scratch evaluation of it, never holds the pair. So a data
/// error is recorded with its pair's weight in that term, and <see cref="ThrowIfAny"/> rethrows
/// the first one whose pair's weights do not sum to zero: that pair is in the old or the new state,
/// so the error is real. Errors that are not data errors (<see cref="IsDataError"/>) are not caught.
/// </para>
/// <para>
/// Z64 weights are held exactly (#49): a pair at MAX in both terms has products past a long that
/// cancel, and a checked product or sum would fail the step on it. A <see cref="BigInteger"/>, as
/// a few products near 2^126 can sum past Int128 and still cancel; only failing pairs pay for it.
/// </para>
/// <para>In a trampoline with rounds the step is all of them: what a tick leaves goes on to <see cref="HeldBy"/>.</para>
/// </summary>
internal sealed class DeferredResidualErrors<TWeight>
    where TWeight : struct, IZRing<TWeight>
{
    private Dictionary<object, (TWeight Weight, BigInteger Exact, ExceptionDispatchInfo Error)>? _pending;
    private int _place;

    /// <summary>What holds the errors on; null: this tick is the step.</summary>
    public HeldErrors? HeldBy
    {
        get;
        set
        {
            field = typeof(TWeight) == typeof(Z64) ? value : null;
            _place = field?.NewPlace() ?? 0;
        }
    }

    /// <summary>An error a residual raises from the data (as a step error every engine agrees on):
    /// arithmetic (overflow, division by zero) or a bad text conversion.</summary>
    public static bool IsDataError(Exception e) => e is ArithmeticException or FormatException;

    /// <summary>Hold <paramref name="error"/>, raised by the residual on <paramref name="pair"/> (a value
    /// with value equality naming the pair: key, left row and right row) at the product of
    /// <paramref name="leftWeight"/> and <paramref name="rightWeight"/>.</summary>
    public void Defer(object pair, TWeight leftWeight, TWeight rightWeight, Exception error)
    {
        _pending ??= new Dictionary<object, (TWeight, BigInteger, ExceptionDispatchInfo)>();
        var found = _pending.TryGetValue(pair, out var held);
        if (typeof(TWeight) == typeof(Z64))
        {
            var product = (BigInteger)Unsafe.As<TWeight, Z64>(ref leftWeight).Value * Unsafe.As<TWeight, Z64>(ref rightWeight).Value;
            _pending[pair] = found
                ? (held.Weight, held.Exact + product, held.Error)
                : (default, product, ExceptionDispatchInfo.Capture(error));
            return;
        }

        var weight = TWeight.Multiply(leftWeight, rightWeight);
        _pending[pair] = found
            ? (TWeight.Add(held.Weight, weight), default, held.Error)
            : (weight, default, ExceptionDispatchInfo.Capture(error));
    }

    /// <summary>At the end of the step's terms: rethrow the first held error whose pair has a non-zero
    /// net weight, or have it held on (<see cref="HeldBy"/>), and forget the rest.</summary>
    public void ThrowIfAny()
    {
        if (_pending is null)
        {
            return;
        }

        var pending = _pending;
        _pending = null;
        foreach (var (pair, held) in pending)
        {
            if (HeldBy is { } on)
            {
                if (!held.Exact.IsZero)
                {
                    on.Add(_place, pair, held.Exact, held.Error);
                }
            }
            else if (typeof(TWeight) == typeof(Z64) ? !held.Exact.IsZero : !TWeight.IsZero(held.Weight))
            {
                held.Error.Throw();
            }
        }
    }
}
