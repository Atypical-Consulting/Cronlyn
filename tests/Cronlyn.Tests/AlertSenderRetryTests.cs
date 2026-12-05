using System.Net;
using Cronlyn.Engine;
using Cronlyn.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cronlyn.Tests;

/// <summary>
/// The retry time an alert delivery publishes (<see cref="AlertSender.NextRetryAt"/>) is never earlier than the timer it waits on, even when
/// the clock moves while that timer is being armed: a test clock moved to the published time always fires the retry.
/// </summary>
/// <remarks>
/// Nothing signals the publication itself (a hand-off between threads, not a wait on the clock), so the test spins on it, bounded, as
/// <c>CronlynTestContext.WaitUntilIdleAsync</c> does on <c>AlertMonitor.IsBusy</c>; no fake time passes while it spins.
/// </remarks>
public class AlertSenderRetryTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(false, 2)] // the clock reaches the retry time before the timer exists: the original stall
    [InlineData(true, 1)] // the clock moves after the timer is armed, before the time is published
    public async Task A_retry_fires_at_the_published_time_when_the_clock_moves_while_its_timer_is_armed(bool afterArming, int minutes)
    {
        var clock = new TestClock(Start);
        var endpoint = new FailOnceEndpoint(clock);
        var sender = new AlertSender(
            new StubTransport(endpoint),
            new CronlynBuilder(new ServiceCollection(), isClient: false),
            new MovesWhileArming(clock, TimeSpan.FromMinutes(minutes), afterArming),
            NullLogger<AlertSender>.Instance);

        sender.Deliver(new AlertChannel("ops", AlertChannelType.Slack, new Uri("https://hooks.example.test/ops"), null), Message);

        // The first post fails; the delivery arms its retry timer, then publishes when it is due.
        var retry = await clock.TimerAsync(t => t.Due == AlertSender.RetryInterval, "the delivery arms its retry timer");
        SpinWait.SpinUntil(() => !sender.IsPosting, TimeSpan.FromSeconds(30)).ShouldBeTrue("the delivery never published a retry time later than now");
        sender.NextRetryAt!.Value.ShouldBeGreaterThanOrEqualTo(retry.ArmedAt + retry.Due);

        clock.SetUtcNow(sender.NextRetryAt!.Value);

        await clock.UntilAsync(() => Task.FromResult(endpoint.Posts == 2), "the retry posts");
        SpinWait.SpinUntil(() => sender.Delivered == 1, TimeSpan.FromSeconds(30)).ShouldBeTrue("the delivery did not end after its retry succeeded");
    }

    private static AlertMessage Message => new("failing", "incident-1", null, "sync-invoices", null, Start, null, "sync-invoices keeps failing");

    /// <summary>Moves the clock by <paramref name="by"/> the first time a retry timer is created, before or after arming it.</summary>
    private sealed class MovesWhileArming(TestClock clock, TimeSpan by, bool afterArming) : TimeProvider
    {
        private int _moved;

        public override DateTimeOffset GetUtcNow() => clock.GetUtcNow();

        public override long GetTimestamp() => clock.GetTimestamp();

        public override long TimestampFrequency => clock.TimestampFrequency;

        public override TimeZoneInfo LocalTimeZone => clock.LocalTimeZone;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var move = dueTime == AlertSender.RetryInterval && Interlocked.Exchange(ref _moved, 1) == 0;
            if (move && !afterArming)
            {
                clock.Advance(by);
            }

            var timer = clock.CreateTimer(callback, state, dueTime, period);
            if (move && afterArming)
            {
                clock.Advance(by);
            }

            return timer;
        }
    }

    /// <summary>Answers HTTP 500 to the first post and 200 to the next ones, and pulses the clock after each.</summary>
    private sealed class FailOnceEndpoint(TestClock clock) : HttpMessageHandler
    {
        private int _posts;

        public int Posts => Volatile.Read(ref _posts);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var post = Interlocked.Increment(ref _posts);
            clock.Pulse();
            return Task.FromResult(new HttpResponseMessage(post == 1 ? HttpStatusCode.InternalServerError : HttpStatusCode.OK));
        }
    }

    private sealed class StubTransport(HttpMessageHandler handler) : AlertTransport
    {
        public override HttpMessageHandler CreateHandler() => handler;
    }
}
