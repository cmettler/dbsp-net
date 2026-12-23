// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Circuit;

namespace DbspNet.Core.Operators.Trampoline;

/// <summary>
/// What the replicas of a trampoline agree on after each tick of their inner circuits, so that all run the
/// same ones. It is the inner circuits' end-of-tick barrier too: no replica starts a tick before every
/// other has read what the last one's exchanges sent it (<see cref="ExchangeCoordinator{T}"/>).
/// </summary>
/// <remarks>
/// Two mailboxes in turn: a replica writes one again only after the other's barrier, which nobody passes
/// before having read the first.
/// </remarks>
internal sealed class TrampolinePeers
{
    private readonly ExchangeCoordinator<long> _even;
    private readonly ExchangeCoordinator<long> _odd;
    private readonly int _worker;
    private readonly CancellationToken _abort;
    private bool _isOdd;

    private TrampolinePeers(ExchangeCoordinator<long> even, ExchangeCoordinator<long> odd, int worker, CancellationToken abort)
    {
        _even = even;
        _odd = odd;
        _worker = worker;
        _abort = abort;
    }

    /// <summary>The peers of the replica <paramref name="builder"/> builds; null when it is the only one.</summary>
    public static TrampolinePeers? Of(CircuitBuilder builder) =>
        builder.Rendezvous<long>("trampoline") is var (even, worker, abort)
            ? new(even, builder.Rendezvous<long>("trampoline")!.Value.Coordinator, worker, abort)
            : null;

    /// <summary>The least of the replicas' values.</summary>
    public long Least(long mine)
    {
        var mailbox = _isOdd ? _odd : _even;
        _isOdd = !_isOdd;
        for (var to = 0; to < mailbox.Workers; to++)
        {
            mailbox.Publish(_worker, to, mine);
        }

        mailbox.Wait(_abort);
        var least = mine;
        for (var from = 0; from < mailbox.Workers; from++)
        {
            least = Math.Min(least, mailbox.Read(from, _worker));
        }

        return least;
    }
}
