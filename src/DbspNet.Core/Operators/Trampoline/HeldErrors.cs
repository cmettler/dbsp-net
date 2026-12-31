// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Numerics;
using System.Runtime.ExceptionServices;
using DbspNet.Core.Algebra;
using DbspNet.Core.Circuit;
using DbspNet.Core.Collections;

namespace DbspNet.Core.Operators.Trampoline;

/// <summary>
/// The errors of the data in one step of a trampoline with rounds, held until the step's end (docs/design-trampoline.md, Errors).
/// <para>
/// A step feeds its rounds one after another, the imports' change first. So a row that the step takes away in a later round is
/// there with an entry that the step brings, though never at a step's end: <c>6 / f.k</c> for the two is no error of the program.
/// An expression that raises gives nothing for its row now, and the error is held with the row's weight. What the step takes back
/// has the same error with the opposite weight. What is left at the end is there, and so is its error.
/// </para>
/// <para>
/// What gives nothing for a row gives nothing when the row is taken back, so the state behind it is right for the rows that are left.
/// </para>
/// </summary>
/// <remarks>One per replica. The replicas are built alike, so a place in the circuit has the same number at each, and a row whose
/// two weights are at two workers is one error (<see cref="ThrowIfAny"/>).</remarks>
internal sealed class HeldErrors
{
    private readonly Dictionary<(int Place, object Row), (BigInteger Weight, ExceptionDispatchInfo Error)> _held = [];
    private int _places;

    /// <summary>The number of a place in the circuit where a row may raise.</summary>
    public int NewPlace() => _places++;

    /// <summary><paramref name="step"/> for the rows of <paramref name="input"/>: null for one that raises an error that
    /// <paramref name="isOfTheData"/>, which is held.</summary>
    public Func<TIn, TOut?> Hold<TIn, TOut>(Stream<ZSet<TIn, Z64>> input, Func<TIn, TOut?> step, Func<Exception, bool> isOfTheData)
        where TIn : notnull
        where TOut : class
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(step);
        ArgumentNullException.ThrowIfNull(isOfTheData);
        var place = NewPlace();
        return row =>
        {
            try
            {
                return step(row);
            }
            catch (Exception e) when (isOfTheData(e) && input.Current.WeightOf(row).Value is not 0 and var weight)
            {
                Add(place, row, weight, ExceptionDispatchInfo.Capture(e));
                return null;
            }
        };
    }

    /// <summary>Holds an error raised at <paramref name="place"/> by <paramref name="row"/>, a value with value equality.</summary>
    public void Add(int place, object row, BigInteger weight, ExceptionDispatchInfo error) =>
        _held[(place, row)] = _held.TryGetValue((place, row), out var held) ? (held.Weight + weight, held.Error) : (weight, error);

    public void Clear() => _held.Clear();

    /// <summary>Of what all <paramref name="replicas"/> hold: throws the first error whose weights do not sum to zero, and forgets
    /// them all.</summary>
    public static void ThrowIfAny(IEnumerable<HeldErrors?> replicas)
    {
        HeldErrors? all = null;
        foreach (var replica in replicas)
        {
            if (replica is null || replica._held.Count == 0)
            {
                continue;
            }

            if (all is null)
            {
                all = replica;
                continue;
            }

            foreach (var ((place, row), (weight, error)) in replica._held)
            {
                all.Add(place, row, weight, error);
            }

            replica.Clear();
        }

        if (all is null)
        {
            return;
        }

        var left = all._held.Values.FirstOrDefault(h => !h.Weight.IsZero).Error;
        all.Clear();
        left?.Throw();
    }
}
