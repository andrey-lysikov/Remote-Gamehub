//  Copyright © AndreyLysikov
//  SPDX-License-Identifier: Apache-2.0

using System.Buffers.Binary;
using RemoteGameHub.Protocol;
using Xunit;

namespace RemoteGameHub.Tests;

public class FrameFecStatusTests
{
    private static byte[] Payload(int totalData = 20, int receivedData = 18,
                                  int totalParity = 4, int receivedParity = 3,
                                  ushort missingBeforeHighest = 1)
    {
        var bytes = new byte[21];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, 0x89ABCDEF);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(4), 0xFFFE);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(6), 0xFF00);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(8), missingBeforeHighest);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(10), (ushort)totalData);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(12), (ushort)totalParity);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(14), (ushort)receivedData);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(16), (ushort)receivedParity);
        bytes[18] = 20;
        bytes[19] = 1;
        bytes[20] = 4;
        return bytes;
    }

    [Fact]
    public void The_wire_fields_are_big_endian_and_21_bytes_long()
    {
        Assert.True(FrameFecStatus.TryRead(Payload(), out var status));

        Assert.Equal(0x89ABCDEFu, status.FrameIndex);
        Assert.Equal(0xFFFE, status.HighestReceivedSequenceNumber);
        Assert.Equal(0xFF00, status.NextContiguousSequenceNumber);
        Assert.Equal(1, status.MissingPacketsBeforeHighestReceived);
        Assert.Equal(20, status.TotalDataPackets);
        Assert.Equal(4, status.TotalParityPackets);
        Assert.Equal(18, status.ReceivedDataPackets);
        Assert.Equal(3, status.ReceivedParityPackets);
        Assert.Equal(20, status.FecPercentage);
        Assert.Equal(1, status.MultiFecBlockIndex);
        Assert.Equal(4, status.MultiFecBlockCount);
        Assert.Equal(2, status.MissingDataPackets);
        Assert.Equal(1, status.MissingParityPackets);
    }

    [Fact]
    public void A_report_with_no_missing_shards_is_still_an_abandoned_block()
    {
        Assert.True(FrameFecStatus.TryRead(Payload(receivedData: 20, receivedParity: 4,
                                                  missingBeforeHighest: 0), out var status));
        Assert.Equal(0, status.MissingDataPackets);
        Assert.Equal(0, status.MissingParityPackets);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(6)]
    [InlineData(22)]
    [InlineData(23)]
    [InlineData(24)]
    public void Other_packet_sizes_are_not_misread_as_fec(int length)
    {
        Assert.False(FrameFecStatus.TryRead(new byte[length], out _));
    }

    [Fact]
    public void The_control_stream_emits_the_fec_event_and_still_ignores_rgb_led()
    {
        using var stream = new ControlStream(0, "127.0.0.1", new byte[16]);
        var received = 0;
        stream.FecReported += status =>
        {
            received++;
            Assert.Equal(0x89ABCDEFu, status.FrameIndex);
        };

        var body = Payload();
        var plaintext = new byte[4 + body.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(plaintext, 0x5502);
        BinaryPrimitives.WriteUInt16LittleEndian(plaintext.AsSpan(2), (ushort)body.Length);
        body.CopyTo(plaintext.AsSpan(4));
        stream.PlaintextForTest(plaintext);

        BinaryPrimitives.WriteUInt16LittleEndian(plaintext.AsSpan(2), 6);
        stream.PlaintextForTest(plaintext.AsSpan(0, 10));

        Assert.Equal(1, received);
    }

    [Fact]
    public void Impossible_counters_and_block_indexes_are_rejected()
    {
        Assert.False(FrameFecStatus.TryRead(Payload(receivedData: 21), out _));
        var badBlock = Payload();
        badBlock[19] = 4;
        Assert.False(FrameFecStatus.TryRead(badBlock, out _));
    }

    private static FrameFecStatus Status(uint frame, byte block = 1,
                                         ushort receivedData = 18, ushort receivedParity = 3,
                                         ushort gaps = 1) => new(frame, 23, 3, gaps, 20, 4,
                                         receivedData, receivedParity, 20, block, 4);

    [Fact]
    public void A_late_arrival_does_not_double_count_a_closed_sequence_gap()
    {
        var status = Status(100, receivedData: 18, receivedParity: 3, gaps: 0) with
        {
            HighestReceivedSequenceNumber = 26,
            NextContiguousSequenceNumber = 3,
        };

        Assert.Equal(2, status.ContiguousMissingPackets);
        Assert.Equal(2, status.MissingDataPackets);
    }

    [Fact]
    public void A_sequence_wrap_is_not_a_negative_gap()
    {
        var status = Status(100) with
        {
            HighestReceivedSequenceNumber = 0,
            NextContiguousSequenceNumber = 65535,
            ReceivedDataPackets = 2,
            ReceivedParityPackets = 0,
        };

        Assert.Equal(0, status.ContiguousMissingPackets);
    }

    [Fact]
    public void An_incomplete_block_without_counter_differences_is_still_a_report()
    {
        var aggregator = new FecReportAggregator();
        var observed = 0;
        aggregator.LossObserved += () => observed++;

        aggregator.Add(Status(100, receivedData: 20, receivedParity: 4, gaps: 0)
            with { HighestReceivedSequenceNumber = 27, NextContiguousSequenceNumber = 3 });

        Assert.Equal(0, observed);
        Assert.Equal(1, aggregator.Take().Reports);
    }

    [Fact]
    public void Duplicate_unsequenced_reports_are_one_block_not_extra_loss()
    {
        var aggregator = new FecReportAggregator();
        var first = Status(101, receivedData: 18, receivedParity: 3, gaps: 1) with
        {
            HighestReceivedSequenceNumber = 24,
        };
        aggregator.Add(first);
        aggregator.Add(first);

        var totals = aggregator.Take();
        Assert.Equal(1, totals.Reports);
        Assert.Equal(1, totals.ReportsWithMissingData);
        Assert.Equal(2, totals.MissingData);
        Assert.Equal(1, totals.MissingParity);
        Assert.Equal(0, totals.SequenceGaps);
        Assert.Equal(0, aggregator.Take().Reports);
    }

    [Fact]
    public void Each_block_of_a_multi_block_frame_is_aggregated()
    {
        var aggregator = new FecReportAggregator();
        aggregator.Add(Status(200, block: 0));
        aggregator.Add(Status(200, block: 1));
        aggregator.Add(Status(201, block: 0, receivedData: 20, receivedParity: 4, gaps: 0)
            with { HighestReceivedSequenceNumber = 27, NextContiguousSequenceNumber = 3 });

        var totals = aggregator.Take();
        Assert.Equal(3, totals.Reports);
        Assert.Equal(4, totals.MissingData);
        Assert.Equal(2, totals.MissingParity);
        Assert.Equal(0, totals.SequenceGaps);
    }
}
