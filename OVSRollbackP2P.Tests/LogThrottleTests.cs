// LogThrottleTests.cs
using OVS.Rollback.Core;
using Xunit;

namespace OVS.Rollback.P2P.Tests;

/// <summary>
/// The pure throttle behind the engine's prediction line (Core/LogThrottle): the first limit events of a window are
/// logged, the rest are counted and reported once when the window has ended. The wiring in RollbackServer has no
/// socket-free harness.
/// </summary>
public class LogThrottleTests
{
    private const long Window = 1000;
    private const long Start = 50_000;

    [Fact]
    public void The_first_limit_events_of_a_window_are_logged_and_the_next_are_not()
    {
        var throttle = new LogThrottle(3, Window);
        Assert.True(throttle.Record(Start, 1));
        Assert.True(throttle.Record(Start + 1, 1));
        Assert.True(throttle.Record(Start + 2, 1));
        Assert.False(throttle.Record(Start + 3, 1));
        Assert.False(throttle.Record(Start + Window - 1, 1));
    }

    [Fact]
    public void Suppressed_events_and_their_weights_are_summed()
    {
        var throttle = new LogThrottle(1, Window);
        Assert.True(throttle.Record(Start, 100));           // logged: not in the summary
        Assert.False(throttle.Record(Start + 10, 4));
        Assert.False(throttle.Record(Start + 20, 6));
        Assert.False(throttle.Record(Start + 30, 2));

        Assert.True(throttle.TryTakeSummary(Start + Window, out int events, out long weight));
        Assert.Equal(3, events);
        Assert.Equal(12L, weight);
    }

    [Fact]
    public void No_summary_while_the_window_is_open()
    {
        var throttle = new LogThrottle(1, Window);
        throttle.Record(Start, 1);
        throttle.Record(Start + 1, 1);
        Assert.False(throttle.TryTakeSummary(Start + 1, out _, out _));
        Assert.False(throttle.TryTakeSummary(Start + Window - 1, out _, out _));
    }

    [Fact]
    public void Exactly_one_summary_after_the_window_ends()
    {
        var throttle = new LogThrottle(2, Window);
        throttle.Record(Start, 1);
        throttle.Record(Start, 1);
        throttle.Record(Start, 5);
        throttle.Record(Start, 7);

        Assert.True(throttle.TryTakeSummary(Start + Window + 5, out int events, out long weight));
        Assert.Equal(2, events);
        Assert.Equal(12L, weight);
        Assert.False(throttle.TryTakeSummary(Start + Window + 6, out events, out weight));
        Assert.Equal(0, events);
        Assert.Equal(0L, weight);
        Assert.False(throttle.TryTakeSummary(Start + 5 * Window, out _, out _));
    }

    [Fact]
    public void No_summary_when_nothing_was_suppressed()
    {
        var throttle = new LogThrottle(3, Window);
        throttle.Record(Start, 1);
        throttle.Record(Start + 1, 1);
        throttle.Record(Start + 2, 1);
        Assert.False(throttle.TryTakeSummary(Start + Window, out _, out _));
        Assert.False(new LogThrottle(3, Window).TryTakeSummary(Start, out _, out _));
    }

    [Fact]
    public void An_event_after_the_window_ends_is_logged_and_starts_a_new_window()
    {
        var throttle = new LogThrottle(1, Window);
        Assert.True(throttle.Record(Start, 1));
        Assert.False(throttle.Record(Start + 1, 1));

        long second = Start + Window + 300;
        Assert.True(throttle.Record(second, 1));
        Assert.False(throttle.Record(second + 1, 1));
        // The new window runs from its own first event, not from the end of the old one.
        Assert.False(throttle.Record(second + Window - 1, 1));
        Assert.True(throttle.Record(second + Window, 1));
    }

    [Fact]
    public void An_event_after_the_window_ends_does_not_lose_the_ended_windows_summary()
    {
        var throttle = new LogThrottle(1, Window);
        throttle.Record(Start, 1);
        throttle.Record(Start + 1, 3);
        throttle.Record(Start + 2, 4);

        long second = Start + Window + 10;
        Assert.True(throttle.Record(second, 50));      // opens the next window before the summary was taken
        Assert.False(throttle.Record(second + 1, 9));  // suppressed in the new, still open window

        Assert.True(throttle.TryTakeSummary(second + 2, out int events, out long weight));
        Assert.Equal(2, events);
        Assert.Equal(7L, weight);
        Assert.False(throttle.TryTakeSummary(second + 3, out _, out _));

        Assert.True(throttle.TryTakeSummary(second + Window, out events, out weight));
        Assert.Equal(1, events);
        Assert.Equal(9L, weight);
    }

    [Fact]
    public void A_window_has_ended_when_exactly_window_ticks_have_passed()
    {
        var throttle = new LogThrottle(1, Window);
        throttle.Record(Start, 1);
        throttle.Record(Start + 1, 2);
        Assert.False(throttle.TryTakeSummary(Start + Window - 1, out _, out _));
        Assert.True(throttle.TryTakeSummary(Start + Window, out int events, out long weight));
        Assert.Equal(1, events);
        Assert.Equal(2L, weight);

        var other = new LogThrottle(1, Window);
        Assert.True(other.Record(Start, 1));
        Assert.False(other.Record(Start + Window - 1, 1));
        Assert.True(other.Record(Start + Window, 1));   // a new window: logged
    }

    [Fact]
    public void A_limit_of_zero_logs_nothing_and_still_summarizes()
    {
        var throttle = new LogThrottle(0, Window);
        Assert.False(throttle.Record(Start, 2));
        Assert.False(throttle.Record(Start + 1, 3));
        Assert.True(throttle.TryTakeSummary(Start + Window, out int events, out long weight));
        Assert.Equal(2, events);
        Assert.Equal(5L, weight);
    }

    [Fact]
    public void Taking_all_reports_the_open_windows_suppressed_events_once()
    {
        var throttle = new LogThrottle(1, Window);
        throttle.Record(Start, 1);
        throttle.Record(Start + 1, 3);
        Assert.False(throttle.Record(Start + 2, 4));

        Assert.True(throttle.TryTakeAll(out int events, out long weight));
        Assert.Equal(2, events);
        Assert.Equal(7L, weight);
        Assert.False(throttle.TryTakeAll(out _, out _));
        Assert.False(throttle.TryTakeSummary(Start + Window, out _, out _));
    }
}
