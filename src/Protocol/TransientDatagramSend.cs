//  Copyright © AndreyLysikov
//  SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Net.Sockets;
using RemoteGameHub.App;

namespace RemoteGameHub.Protocol;

// A blocking UDP send retries only errors that Windows documents as temporary resource pressure.
// Success means this exact datagram was accepted once; false leaves the packet unsent.
internal static class TransientDatagramSend
{
    internal const int MaxAttempts = 8;

    internal static bool Send(Socket socket, ReadOnlySpan<byte> datagram, EndPoint peer, string stream,
                              Func<Socket, ReadOnlySpan<byte>, EndPoint, int>? send = null,
                              Action<int>? delay = null)
    {
        send ??= static (socket, bytes, peer) => socket.SendTo(bytes, peer);
        delay ??= Thread.Sleep;

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            try
            {
                send(socket, datagram, peer);
                return true;
            }
            catch (SocketException error) when (EnetHost.IsTransientSendError(error.SocketErrorCode))
            {
                if (attempt == MaxAttempts)
                {
                    Log.WarnOccasionally("transient " + stream + " send",
                        $"the network stack has no buffers for {stream} ({error.SocketErrorCode}) " +
                        $"after {MaxAttempts} tries; this datagram is left for the protocol to handle");
                    return false;
                }

                delay(attempt < 3 ? 0 : 1 << (attempt - 3));
            }
        }

        return false;
    }
}

// Moonlight sends this only for a block it could not finish without recovery or had to abandon.
// Every accepted report is counted once; the last value per block suppresses an ENet duplicate.
internal sealed class FecReportAggregator
{
    private readonly object _gate = new();
    private readonly Dictionary<(uint Frame, byte Block), FrameFecStatus> _last = new();
    private readonly Queue<(uint Frame, byte Block)> _order = new();
    private Snapshot _totals;

    internal event Action? LossObserved;

    internal void Add(FrameFecStatus status)
    {
        var key = (status.FrameIndex, status.MultiFecBlockIndex);
        lock (_gate)
        {
            if (_last.TryGetValue(key, out var previous) && previous == status) return;
            if (_last.Count == 0) _totals = default;
            _last[key] = status;
            _order.Enqueue(key);
            Include(status);

            // FEC reports arrive every 100 ms. The bounded cache only suppresses an exact duplicate;
            // an expired report is not removed from totals that the ten-second log has counted.
            while (_order.Count > 256) _last.Remove(_order.Dequeue());
        }

        if (status.MissingDataPackets > 0 || status.MissingParityPackets > 0 ||
            status.ContiguousMissingPackets > 0)
            LossObserved?.Invoke();
    }

    private void Include(FrameFecStatus status)
    {
        _totals.Reports++;
        _totals.MissingData += status.MissingDataPackets;
        _totals.MissingParity += status.MissingParityPackets;
        _totals.SequenceGaps += status.ContiguousMissingPackets;
        if (status.MissingDataPackets > 0) _totals.ReportsWithMissingData++;
    }

    internal Snapshot Take()
    {
        lock (_gate)
        {
            var answer = _totals;
            _totals = default;
            _last.Clear();
            _order.Clear();
            return answer;
        }
    }

    internal struct Snapshot
    {
        internal long Reports;
        internal long ReportsWithMissingData;
        internal long MissingData;
        internal long MissingParity;
        internal long SequenceGaps;
    }
}
