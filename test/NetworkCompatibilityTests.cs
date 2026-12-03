//  Copyright © AndreyLysikov
//  SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Net.Sockets;
using RemoteGameHub.Protocol;
using Xunit;

namespace RemoteGameHub.Tests;

public class NetworkCompatibilityTests
{
    private static readonly IPEndPoint Peer = new(IPAddress.Loopback, 47998);

    [Theory]
    [InlineData(SocketError.NoBufferSpaceAvailable, true)]
    [InlineData(SocketError.WouldBlock, true)]
    [InlineData(SocketError.ConnectionReset, false)]
    [InlineData(SocketError.NetworkUnreachable, false)]
    [InlineData(SocketError.MessageSize, false)]
    public void Only_transient_buffer_errors_are_retried(SocketError error, bool expected)
    {
        Assert.Equal(expected, EnetHost.IsTransientSendError(error));
    }

    [Fact]
    public void A_temporary_shortage_retries_the_same_bytes_until_they_are_sent_once()
    {
        using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        var payload = Enumerable.Range(0, 256).Select(index => (byte)index).ToArray();
        var calls = 0;
        var delays = new List<int>();
        var sent = TransientDatagramSend.Send(sender, payload, Peer, "test",
            (_, bytes, _) =>
            {
                Assert.Equal(payload, bytes.ToArray());
                calls++;
                if (calls < 3) throw new SocketException((int)SocketError.NoBufferSpaceAvailable);
                return bytes.Length;
            }, delays.Add);

        Assert.True(sent);
        Assert.Equal(3, calls);
        Assert.Equal(new[] { 0, 0 }, delays);
    }

    [Fact]
    public void Persistent_buffer_exhaustion_is_bounded_and_never_acks_an_unsent_datagram()
    {
        using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        var calls = 0;
        var delays = new List<int>();
        var sent = TransientDatagramSend.Send(sender, new byte[16], Peer, "test",
            (_, bytes, _) =>
            {
                calls++;
                throw new SocketException((int)SocketError.WouldBlock);
            }, delays.Add);

        Assert.False(sent);
        Assert.Equal(TransientDatagramSend.MaxAttempts, calls);
        Assert.Equal(TransientDatagramSend.MaxAttempts - 1, delays.Count);
        Assert.True(delays[^1] > delays[0]);
    }

    [Fact]
    public void A_permanent_socket_failure_is_not_retried()
    {
        using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        var calls = 0;
        Assert.Throws<SocketException>(() => TransientDatagramSend.Send(sender, new byte[16], Peer, "test",
            (_, bytes, _) =>
            {
                calls++;
                throw new SocketException((int)SocketError.MessageSize);
            }, _ => { }));
        Assert.Equal(1, calls);
    }
}
