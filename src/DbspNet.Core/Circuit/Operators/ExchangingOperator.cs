// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
namespace DbspNet.Core.Circuit.Operators;

/// <summary>
/// An operator that meets its other replicas in the middle of its step: none may <see cref="Receive"/> before all
/// have done <see cref="Send"/>. Said in halves, so that the replicas can also be stepped by one thread, one after the
/// other, which then meets nobody (<see cref="RootCircuit.StepTogether"/>).
/// </summary>
internal interface IMeetingOperator : IOperator
{
    /// <summary>How many of the build's coordinators it accounts for, its own and those of a circuit in it. A circuit
    /// in which that is not all of them has an operator that meets others unsaid, and cannot be stepped so.</summary>
    int Coordinators { get; }

    /// <summary>What comes before the meeting.</summary>
    void Send();

    /// <summary>Wait, on this replica's own thread, until all have sent.</summary>
    void Meet();

    /// <summary>All replicas have sent, on this thread: do for all what remains of the meeting. False when that is
    /// more than one thread should do, or when some of it is still to be done at <paramref name="latest"/> (a time stamp);
    /// every replica then has to <see cref="Meet"/> on its own.</summary>
    bool MeetHere(long latest);

    /// <summary>What comes after it.</summary>
    void Receive();
}

/// <summary>An exchange: send a bucket to every worker, wait, receive one from each.</summary>
internal abstract class ExchangingOperator<T>(ExchangeCoordinator<T> coordinator, int worker, CancellationToken abort)
    : IMeetingOperator
{
    public int Coordinators => 1;

    public void Step()
    {
        Send();
        Meet();
        Receive();
    }

    public abstract void Send();

    public void Meet()
    {
        if (!StepProfiler.Active)
        {
            coordinator.Wait(abort);
            return;
        }

        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        var mark = StepProfiler.PhaseMark.Now();
        coordinator.Wait(abort);
        StepProfiler.RecordWait(worker, System.Diagnostics.Stopwatch.GetTimestamp() - start);
        if (HasPhases)
        {
            StepProfiler.RecordPhase(StepProfiler.XPhase.Wait, ref mark);
        }
    }

    public bool MeetHere(long latest) => true;

    public abstract void Receive();

    /// <summary>Whether there is nothing to send to anybody, given that the input is <paramref name="empty"/>: most ticks of
    /// a trampoline bring most workers nothing, and then there is nothing to allocate either. Nor to publish: whoever read
    /// the last tick's buckets took them (<see cref="ExchangeCoordinator{T}.Take"/>).</summary>
    protected static bool SendsNothing(bool empty) => empty && !StepProfiler.Active && !ExchangeCensus.Enabled;

    /// <summary>Whether nobody has sent this worker anything.</summary>
    protected bool ReceivesNothing()
    {
        if (StepProfiler.Active)
        {
            return false;
        }

        for (var from = 0; from < coordinator.Workers; from++)
        {
            if (!EqualityComparer<T>.Default.Equals(coordinator.Read(from, worker), default))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Whether the profile shows the parts of its step.</summary>
    protected virtual bool HasPhases => true;
}
