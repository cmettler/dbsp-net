// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Diagnostics;
using DbspNet.Core.Circuit.Operators;

namespace DbspNet.Core.Circuit;

/// <summary>When one thread runs a tick for all workers (docs/design-trampoline.md, Small ticks on one thread).</summary>
/// <param name="Microseconds">How long one thread may run a tick before every worker goes on with its part. About what
/// a tick costs that all of them run, so that a tick never takes much more than twice what the better way takes.</param>
internal record Together(double Microseconds)
{
    /// <summary>Tests: asked instead of the clock, before each replica's way to its next meeting.</summary>
    internal Func<bool>? Enough { get; init; }
}

/// <summary>When the thread that asks a <see cref="ParallelCircuit"/> for a step runs it for all workers.</summary>
/// <param name="Rows">A step with so many rows to begin with is run by every worker from the start: one thread would hardly
/// be done with it in time.</param>
/// <param name="Microseconds"><inheritdoc cref="Together" path="/param[@name='Microseconds']"/></param>
internal sealed record StepTogether(int Rows, double Microseconds) : Together(Microseconds)
{
    /// <summary>
    /// How long the whole step may take on that thread, in microseconds, with what its trampolines take. Waking the workers
    /// is nothing beside that, and they free memory while they wait and are watched for a hang.
    /// </summary>
    internal double Longest { get; init; } = 10_000;

    /// <summary>For how many steps at most none is begun after one that was too large (<see cref="SmallSteps"/>).</summary>
    internal int LongestRest { get; init; } = 32;

    /// <summary>For a circuit of <paramref name="workers"/> replicas that meet <paramref name="meetings"/> times in a step:
    /// about what it costs to wake them and to have them meet.</summary>
    internal static StepTogether For(int workers, int meetings) => new(Rows: 64, Microseconds: workers * (25 + (2 * meetings)));
}

/// <summary>How long the one thread has been at a tick.</summary>
internal sealed class TogetherClock(Together together)
{
    private long _until;
    private long _latest;

    /// <summary>A tick begins. A trampoline in it leaves its ticks to all workers from <paramref name="latest"/> on.</summary>
    internal void Start(long latest)
    {
        _latest = latest;
        _until = After(together.Microseconds);
    }

    /// <summary>Whether every worker should go on with its part now.</summary>
    internal bool IsUp => together.Enough?.Invoke() ?? Stopwatch.GetTimestamp() >= _until;

    /// <summary>
    /// <see cref="IMeetingOperator.MeetHere"/>, which does not count: only a trampoline takes time there, for ticks that one
    /// thread would run for the others in any case.
    /// </summary>
    internal bool MeetHere(IMeetingOperator meeting)
    {
        var start = Stopwatch.GetTimestamp();
        var met = meeting.MeetHere(_latest);
        _until += Stopwatch.GetTimestamp() - start;
        return met;
    }

    /// <summary>The time stamp <paramref name="microseconds"/> from now; without end if that is far off.</summary>
    internal static long After(double microseconds)
    {
        var ticks = microseconds * Stopwatch.Frequency / 1e6;
        return ticks < long.MaxValue / 4.0 ? Stopwatch.GetTimestamp() + (long)ticks : long.MaxValue / 2;
    }
}

/// <summary>
/// Which steps of a <see cref="ParallelCircuit"/> the thread that asks for them begins for all workers. How much work a
/// step is shows only on the way, so a step that turns out too large costs that thread's time beside the workers'. If steps
/// of some size do so again and again, every worker runs its part of them from the start: for the next 1, 2, 4 and at last
/// <see cref="StepTogether.LongestRest"/> of them. One of that size that is done here halves that again.
/// </summary>
internal sealed class SmallSteps(StepTogether together)
{
    // The least number of rows with which a step was too large lately.
    private long _tooMany = long.MaxValue;
    private int _rest;
    private int _nextRest = 1;

    internal TogetherClock Clock { get; } = new(together);

    /// <summary>Whether to begin a step that has <paramref name="rows"/> to begin with.</summary>
    internal bool Begin(long rows)
    {
        if (rows >= together.Rows)
        {
            return false;
        }

        if (rows >= _tooMany && _rest > 0)
        {
            _rest--;
            return false;
        }

        Clock.Start(TogetherClock.After(together.Longest));
        return true;
    }

    /// <summary>A step that was begun is <paramref name="done"/>, or it was too large.</summary>
    internal void End(long rows, bool done)
    {
        if (!done)
        {
            _tooMany = Math.Min(_tooMany, rows);
            _rest = Math.Min(together.LongestRest, _nextRest);
            _nextRest = Math.Min(together.LongestRest, 2 * _nextRest);
        }
        else if (rows >= _tooMany && (_nextRest /= 2) <= 1)
        {
            _tooMany = long.MaxValue;
            _nextRest = 1;
        }
    }
}
