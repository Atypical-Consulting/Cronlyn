using Microsoft.Extensions.Time.Testing;

namespace Cronlyn.Testing;

/// <summary>
/// A <see cref="FakeTimeProvider"/> that tells the test when the code under test arms or drops a timer: the deterministic sign that it now
/// waits on the fake clock. Waits re-check their condition on every <see cref="Pulse"/> (a timer armed or dropped, or a pulse from a test
/// double), never on a real-time delay; the 30 seconds of real time only bound a wait that would otherwise hang.
/// </summary>
public sealed class TestClock(DateTimeOffset start) : FakeTimeProvider(start)
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);
    private readonly object _gate = new(); // a Monitor, not a Lock: Until waits on it with Monitor.Wait
    private readonly List<ArmedTimer> _timers = [];
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Every timer created on this clock, in creation order.</summary>
    public IReadOnlyList<ArmedTimer> Timers
    {
        get
        {
            lock (_gate)
            {
                return [.. _timers];
            }
        }
    }

    /// <inheritdoc />
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ArmedTimer(this, base.CreateTimer(callback, state, dueTime, period), dueTime, GetUtcNow());
        lock (_gate)
        {
            _timers.Add(timer);
        }

        Pulse();
        return timer;
    }

    /// <summary>Wakes every wait so it checks its condition again: something it watches may have changed.</summary>
    public void Pulse()
    {
        TaskCompletionSource changed;
        lock (_gate)
        {
            changed = _changed;
            _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Monitor.PulseAll(_gate);
        }

        changed.SetResult();
    }

    /// <summary>Waits until <paramref name="condition"/> holds, checking it again on every <see cref="Pulse"/>.</summary>
    public async Task UntilAsync(Func<Task<bool>> condition, string because)
    {
        using var bound = new CancellationTokenSource(Bound);
        while (true)
        {
            Task changed;
            lock (_gate)
            {
                changed = _changed.Task;
            }

            if (await condition())
            {
                return;
            }

            try
            {
                // WaitAsync ignores the token once the task is done: a condition that pulses the clock itself would loop past the bound.
                bound.Token.ThrowIfCancellationRequested();
                await changed.WaitAsync(bound.Token);
            }
            catch (OperationCanceledException exception)
            {
                throw new ShouldAssertException($"Timed out waiting until {because}.", exception);
            }
        }
    }

    /// <summary>Waits until a timer matching <paramref name="match"/> exists, and returns it.</summary>
    public async Task<ArmedTimer> TimerAsync(Func<ArmedTimer, bool> match, string because)
    {
        ArmedTimer? found = null;
        await UntilAsync(() => Task.FromResult((found = Timers.LastOrDefault(match)) is not null), because);
        return found!;
    }

    /// <summary>Blocks the calling thread until <paramref name="condition"/> holds: for a test double called synchronously by the code under test.</summary>
    public void Until(Func<bool> condition, string because)
    {
        var deadline = Environment.TickCount64 + (long)Bound.TotalMilliseconds;
        lock (_gate)
        {
            while (!condition())
            {
                var left = deadline - Environment.TickCount64;
                if (left <= 0 || !Monitor.Wait(_gate, TimeSpan.FromMilliseconds(left)))
                {
                    throw new ShouldAssertException($"Timed out waiting until {because}.");
                }
            }
        }
    }

    /// <summary>A timer of a <see cref="TestClock"/>: when it was armed, for how long, and whether it was dropped.</summary>
    public sealed class ArmedTimer(TestClock clock, ITimer inner, TimeSpan due, DateTimeOffset armedAt) : ITimer
    {
        private volatile bool _disposed;

        /// <summary>The due time it was created with.</summary>
        public TimeSpan Due { get; } = due;

        /// <summary>The fake time it was created at.</summary>
        public DateTimeOffset ArmedAt { get; } = armedAt;

        /// <summary>True once its owner disposed it (a delay that completed or was cancelled).</summary>
        public bool Disposed => _disposed;

        /// <summary>
        /// True while the timer is armed and not yet due (from its creation; <see cref="Change"/> is not tracked): what holds it up is the
        /// clock. A due timer that is not disposed yet is not pending: another thread may still be firing it, since an
        /// <see cref="FakeTimeProvider.Advance"/> made meanwhile moves the time without firing anything.
        /// </summary>
        public bool IsPending => !_disposed && (Due < TimeSpan.Zero || clock.GetUtcNow() < ArmedAt + Due);

        /// <inheritdoc />
        public bool Change(TimeSpan dueTime, TimeSpan period) => inner.Change(dueTime, period);

        /// <inheritdoc />
        public void Dispose()
        {
            inner.Dispose();
            _disposed = true;
            clock.Pulse();
        }

        /// <inheritdoc />
        public async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            _disposed = true;
            clock.Pulse();
        }
    }
}
