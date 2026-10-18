//  Copyright © AndreyLysikov
//  SPDX-License-Identifier: Apache-2.0

using RemoteGameHub.Session;
using Xunit;

namespace RemoteGameHub.Tests;

// When the idle program is due: its minutes from the later of the machine's last use and input.
public class ProgramAutostartTests
{
    private const long Minute = 60_000;

    [Theory]
    [InlineData(5 * Minute, 0, 0, 5, true)]
    [InlineData(5 * Minute - 1, 0, 0, 5, false)]
    [InlineData(10 * Minute, 0, 6 * Minute, 5, false)]
    [InlineData(10 * Minute, 6 * Minute, 0, 5, false)]
    [InlineData(11 * Minute, 6 * Minute, 2 * Minute, 5, true)]
    [InlineData(2 * Minute, 0, 0, 1, true)]
    public void It_is_due_after_its_minutes_of_idle(long now, long idleSince, long lastInput, int minutes,
                                                   bool due)
    {
        Assert.Equal(due, ProgramAutostart.Due(now, idleSince, lastInput, minutes));
    }

    [Fact]
    public void The_page_offers_the_delays_asked_for()
    {
        Assert.Equal(new[] { 1, 3, 5, 7, 9, 15 }, ProgramAutostart.Delays);
    }
}
