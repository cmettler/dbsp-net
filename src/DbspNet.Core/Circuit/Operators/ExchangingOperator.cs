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
    /// <summary>How many of the build's exchanges it accounts for, its own and those of a circuit in it. A circuit
    /// in which that is not all of them has an operator that meets others unsaid, and cannot be stepped so.</summary>
    int Exchanges { get; }

    /// <summary>What comes before the meeting.</summary>
    void Send();

    /// <summary>Wait, on this replica's own thread, until all have sent.</summary>
    void Meet();

    /// <summary>All replicas have sent, on this thread: do for all what remains of the meeting. False when that is
    /// more than one thread should do, or when some of it is still to be done at <paramref name="latest"/> (a time stamp);
    /// every replica then has to <see cref="Meet"/> on its own.</summary>
    bool MeetHere(long latest);

    /// <summary>This replica has met the others through one's <see cref="MeetHere"/>, and is to <see cref="Receive"/> without
    /// a <see cref="Meet"/> of its own.</summary>
    void HasMet();

    /// <summary>What comes after it.</summary>
    void Receive();
}

/// <summary>An exchange: send a bucket to every worker, wait, receive one from each.</summary>
internal abstract class ExchangingOperator<T>(ExchangePort<T> port) : IMeetingOperator
{
    public int Exchanges => 1;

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
            port.Await();
            return;
        }

        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        var mark = StepProfiler.PhaseMark.Now();
        port.Await();
        StepProfiler.RecordWait(port.Worker.LocalIndex, System.Diagnostics.Stopwatch.GetTimestamp() - start);
        if (HasPhases)
        {
            StepProfiler.RecordPhase(StepProfiler.XPhase.Wait, ref mark);
        }
    }

    public bool MeetHere(long latest) => true;

    public void HasMet() => port.AwaitedHere();

    public abstract void Receive();

    /// <summary>Whether there is nothing to send to anybody, given that the input is <paramref name="empty"/>, and then the
    /// sending is done: most ticks of a trampoline bring most workers nothing, and there is nothing to allocate for them
    /// either.</summary>
    protected bool SendsNothing(bool empty)
    {
        if (!empty || StepProfiler.Active || ExchangeCensus.Enabled)
        {
            return false;
        }

        port.Complete();
        return true;
    }

    /// <summary>Whether nobody has sent this worker anything, and then the receiving is done.</summary>
    protected bool ReceivesNothing() => !StepProfiler.Active && port.ReceivesNothing();

    /// <summary>Whether the profile shows the parts of its step.</summary>
    protected virtual bool HasPhases => true;
}
