using Cronlyn.Testing;

namespace Cronlyn.Tests;

/// <summary>
/// FakeTimeProvider fires due timers on one thread at a time: an Advance made while another thread runs a timer callback moves the time
/// but fires nothing, and the other thread fires the due timers once its callback returns. A step that moves the clock again while a timer
/// is armed must therefore not count a timer that is already due as one that waits on the clock.
/// </summary>
public class TestClockTests
{
    [Fact]
    public async Task A_due_timer_that_another_thread_has_not_fired_yet_is_not_pending()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 1, 1, 10, 0, 0, TimeSpan.Zero));
        using var holding = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holder = Task.Run(() => clock.CreateTimer(_ => { holding.Set(); release.Wait(); }, null, TimeSpan.Zero, Timeout.InfiniteTimeSpan));
        holding.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();

        var delay = Task.Delay(TimeSpan.FromSeconds(1), clock);
        var timer = clock.Timers.ShouldHaveSingleItem();
        timer.IsPending.ShouldBeTrue();

        clock.Advance(TimeSpan.FromSeconds(1));
        delay.IsCompleted.ShouldBeFalse();
        timer.IsPending.ShouldBeFalse();

        release.Set();
        await holder;
        await delay.WaitAsync(TimeSpan.FromSeconds(10));
        timer.Disposed.ShouldBeTrue();
    }
}
