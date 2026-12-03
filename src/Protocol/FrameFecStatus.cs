//  Copyright © AndreyLysikov
//  SPDX-License-Identifier: Apache-2.0

using System.Buffers.Binary;

namespace RemoteGameHub.Protocol;

// SS_FRAME_FEC_STATUS, sent by Sunshine-aware Moonlight clients when an FEC block needed recovery
// or was abandoned. All fields on the wire are big-endian, in the packed order of moonlight-common-c.
internal readonly record struct FrameFecStatus(
    uint FrameIndex,
    ushort HighestReceivedSequenceNumber,
    ushort NextContiguousSequenceNumber,
    ushort MissingPacketsBeforeHighestReceived,
    ushort TotalDataPackets,
    ushort TotalParityPackets,
    ushort ReceivedDataPackets,
    ushort ReceivedParityPackets,
    byte FecPercentage,
    byte MultiFecBlockIndex,
    byte MultiFecBlockCount)
{
    internal const int Size = 23;

    internal static bool TryRead(ReadOnlySpan<byte> payload, out FrameFecStatus status)
    {
        status = default;
        if (payload.Length != Size) return false;

        status = new FrameFecStatus(
            BinaryPrimitives.ReadUInt32BigEndian(payload),
            BinaryPrimitives.ReadUInt16BigEndian(payload[4..]),
            BinaryPrimitives.ReadUInt16BigEndian(payload[6..]),
            BinaryPrimitives.ReadUInt16BigEndian(payload[8..]),
            BinaryPrimitives.ReadUInt16BigEndian(payload[10..]),
            BinaryPrimitives.ReadUInt16BigEndian(payload[12..]),
            BinaryPrimitives.ReadUInt16BigEndian(payload[14..]),
            BinaryPrimitives.ReadUInt16BigEndian(payload[16..]),
            payload[18], payload[19], payload[20]);

        return status.TotalDataPackets > 0 &&
               status.ReceivedDataPackets <= status.TotalDataPackets &&
               status.ReceivedParityPackets <= status.TotalParityPackets &&
               status.MissingPacketsBeforeHighestReceived <= status.TotalDataPackets + status.TotalParityPackets &&
               status.MultiFecBlockCount is > 0 and <= 4 &&
               status.MultiFecBlockIndex < status.MultiFecBlockCount;
    }

    internal int MissingDataPackets => TotalDataPackets - ReceivedDataPackets;
    internal int MissingParityPackets => TotalParityPackets - ReceivedParityPackets;
    internal int TotalPackets => TotalDataPackets + TotalParityPackets;
    internal int ReceivedPackets => ReceivedDataPackets + ReceivedParityPackets;

    // receivedPackets counts all received packets, including one below the next contiguous point.
    // If that point is itself absent, no received packet is before it.
    internal int ContiguousMissingPackets => Math.Max(0,
        (ushort)(HighestReceivedSequenceNumber - NextContiguousSequenceNumber) - ReceivedPackets);
}
