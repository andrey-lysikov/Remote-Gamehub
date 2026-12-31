//  Copyright © AndreyLysikov
//  SPDX-License-Identifier: Apache-2.0

using RemoteGameHub.Media;
using Xunit;

namespace RemoteGameHub.Tests;

// Restoring a mode is a driver transition, not one synchronous Win32 call.
public class DisplayModeRestoreTests
{
    private static readonly DisplayMode Original = new(1920, 1080, 60, 32);
    private static readonly DisplayMode Streaming = new(2880, 1800, 60, 32);

    [Fact]
    public void A_mode_already_in_place_needs_no_driver_call()
    {
        var attempts = 0;
        var result = DisplayAdaptation.RetryModeChange(Original, Original,
            () => { attempts++; return true; }, () => Original, () => { });

        Assert.True(result.Succeeded);
        Assert.Equal(0, result.Attempts);
        Assert.Equal(0, attempts);
    }

    [Fact]
    public void A_temporary_refusal_is_retried_and_the_actual_mode_is_read_back()
    {
        var calls = 0;
        DisplayMode? current = Streaming;

        var result = DisplayAdaptation.RetryModeChange(Original, current, () =>
        {
            calls++;
            if (calls == 2) current = Original;
            return calls == 2;
        }, () => current, () => { });

        Assert.True(result.Succeeded);
        Assert.Equal(2, result.Attempts);
        Assert.Equal(2, calls);
    }

    [Fact]
    public void A_successful_call_that_has_not_taken_effect_yet_is_not_accepted()
    {
        var calls = 0;
        DisplayMode? current = Streaming;

        var result = DisplayAdaptation.RetryModeChange(Original, current, () =>
        {
            calls++;
            return true;
        }, () =>
        {
            // Asynchronous transition: the mode arrives only after the second acknowledgement.
            if (calls == 2) current = Original;
            return current;
        }, () => { });

        Assert.True(result.Succeeded);
        Assert.Equal(2, result.Attempts);
    }

    [Fact]
    public void A_driver_that_keeps_refusing_does_not_leave_a_false_success()
    {
        var delays = 0;
        var result = DisplayAdaptation.RetryModeChange(Original, Streaming,
            () => false, () => Streaming, () => delays++, maxAttempts: 4);

        Assert.False(result.Succeeded);
        Assert.Equal(4, result.Attempts);
        Assert.Equal(4, delays);
    }

    [Fact]
    public void The_last_read_is_not_wasted_after_the_last_attempt()
    {
        var delays = 0;
        var result = DisplayAdaptation.RetryModeChange(Original, Streaming,
            () => true, () => Original, () => delays++, maxAttempts: 1);

        Assert.True(result.Succeeded);
        Assert.Equal(1, result.Attempts);
        Assert.Equal(0, delays);
    }

    [Theory]
    [InlineData(59, 60)]
    [InlineData(60, 59)]
    [InlineData(119, 120)]
    [InlineData(120, 119)]
    public void Neighbouring_refresh_rates_do_not_cause_a_driver_call(int actual, int wanted)
    {
        var attempts = 0;
        var result = DisplayAdaptation.RetryModeChange(
            Original with { RefreshHz = wanted }, Original with { RefreshHz = actual },
            () => { attempts++; return true; }, () => Original, () => { });

        Assert.True(result.Succeeded);
        Assert.Equal(0, result.Attempts);
        Assert.Equal(0, attempts);
    }

    [Fact]
    public void A_different_resolution_is_never_the_same_mode()
    {
        var result = DisplayAdaptation.RetryModeChange(Original, Streaming,
            () => false, () => Streaming, () => { }, maxAttempts: 1);

        Assert.False(result.Succeeded);
    }

    [Fact]
    public void A_mode_that_lands_after_the_last_attempt_is_accepted()
    {
        var reads = 0;
        var delays = 0;
        var result = DisplayAdaptation.RetryModeChange(Original, Streaming, () => true, () =>
        {
            reads++;
            return reads == 1 ? Streaming : Original;
        }, () => delays++, maxAttempts: 1);

        Assert.True(result.Succeeded);
        Assert.Equal(1, result.Attempts);
        Assert.Equal(2, reads);
        Assert.Equal(1, delays);
    }
}
