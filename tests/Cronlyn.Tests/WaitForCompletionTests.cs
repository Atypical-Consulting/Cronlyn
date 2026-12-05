using Cronlyn.Storage;
using Cronlyn.Testing;
using Cronlyn.Tests.Payloads;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Tests;

/// <summary>
/// docs/execution.md: a wait with a timeout returns the job as it is at its deadline, even when the clock moves while the wait arms its
/// poll timer: a test clock stopped at the deadline still ends the wait (#45).
/// </summary>
/// <remarks>The node is never started, so the wait's poll timers are the only timers on the clock.</remarks>
public class WaitForCompletionTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(1);

    [Theory]
    [InlineData(1000)] // the clock reaches the deadline before the last poll timer exists: the original stall
    [InlineData(500)] // the clock moves halfway, then the test stops it at the deadline
    public async Task A_wait_returns_at_its_deadline_when_the_clock_moves_while_its_last_poll_is_armed(int movedMs)
    {
        var clock = new TestClock(TestHost.Start);
        var deadline = TestHost.Start + Timeout;
        var moving = new MovesWhileArming(clock, deadline, TimeSpan.FromMilliseconds(movedMs));
        await using var host = await TestHost.StartAsync(cronlyn => cronlyn.AddPingJob(), services => services.AddSingleton<TimeProvider>(moving), start: false);
        var id = await host.Jobs.EnqueueAsync<Ping>(new Ticket("T"));
        var request = new AcquireRequest { NodeId = "node-1", Queues = ["default"], JobNames = ["ping"], Now = clock.GetUtcNow() };
        (await host.Storage.TryAcquireAsync(request)).ShouldNotBeNull().Job.State.ShouldBe(JobState.Running);

        var waiting = host.Jobs.WaitForCompletionAsync(id, Timeout, TestContext.Current.CancellationToken);

        // One second per poll up to deadline - 1 s, where arming the last poll moves the clock.
        for (var second = 1; second < Timeout.TotalSeconds; second++)
        {
            await clock.TimerAsync(t => t.IsPending, "the wait arms its poll");
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        await clock.UntilAsync(() => Task.FromResult(moving.Moved), "the wait arms its last poll");
        if (clock.GetUtcNow() < deadline)
        {
            clock.SetUtcNow(deadline);
        }

        var job = await waiting.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        job.ShouldNotBeNull().State.ShouldBe(JobState.Running);
        clock.GetUtcNow().ShouldBe(deadline);
    }

    /// <summary>Moves the clock by <paramref name="by"/> while creating the first timer armed in the wait's last second, before arming it.</summary>
    private sealed class MovesWhileArming(TestClock clock, DateTimeOffset deadline, TimeSpan by) : TimeProvider
    {
        private int _moving;
        private volatile bool _moved;

        /// <summary>Whether the clock was moved; set after the move, before the timer is armed (which pulses the clock).</summary>
        public bool Moved => _moved;

        public override DateTimeOffset GetUtcNow() => clock.GetUtcNow();

        public override long GetTimestamp() => clock.GetTimestamp();

        public override long TimestampFrequency => clock.TimestampFrequency;

        public override TimeZoneInfo LocalTimeZone => clock.LocalTimeZone;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (clock.GetUtcNow() >= deadline - TimeSpan.FromSeconds(1) && Interlocked.Exchange(ref _moving, 1) == 0)
            {
                clock.Advance(by);
                _moved = true;
            }

            return clock.CreateTimer(callback, state, dueTime, period);
        }
    }
}
