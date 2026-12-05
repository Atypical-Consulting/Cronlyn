using Cronlyn.Testing;

namespace Cronlyn.Specs.Support;

/// <summary>
/// The scenario's clock as a web host without nodes (the MCP endpoint, the HTTP API) sees it: same time, but it knows the timers that host
/// armed, so a step can tell when a request in that host waits on the clock (<see cref="IsWaiting"/>) before it moves the clock.
/// </summary>
public sealed class HostClock(TestClock clock) : TimeProvider
{
    private readonly List<TestClock.ArmedTimer> _timers = [];

    /// <summary>True while a timer this host armed is still pending: a request waits on the clock.</summary>
    public bool IsWaiting
    {
        get
        {
            lock (_timers)
            {
                return _timers.Exists(t => !t.Disposed);
            }
        }
    }

    /// <inheritdoc />
    public override DateTimeOffset GetUtcNow() => clock.GetUtcNow();

    /// <inheritdoc />
    public override long GetTimestamp() => clock.GetTimestamp();

    /// <inheritdoc />
    public override long TimestampFrequency => clock.TimestampFrequency;

    /// <inheritdoc />
    public override TimeZoneInfo LocalTimeZone => clock.LocalTimeZone;

    /// <inheritdoc />
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = (TestClock.ArmedTimer)clock.CreateTimer(callback, state, dueTime, period);
        lock (_timers)
        {
            _timers.Add(timer);
        }

        clock.Pulse();
        return timer;
    }
}
