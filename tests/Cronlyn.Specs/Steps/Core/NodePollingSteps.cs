using System.Globalization;
using Cronlyn.Storage;

namespace Cronlyn.Specs.Steps.Core;

/// <summary>
/// CORE: Scheduling.feature, "A node polls the storage and heartbeats every second". Only the node's own loop and its
/// <c>PollInterval</c> timer drive it: no <c>WaitUntilIdleAsync</c>, no enqueue through <see cref="IJobScheduler"/> (which wakes the node).
/// </summary>
[Binding]
public sealed class NodePollingSteps(CronlynTestContext context)
{
    private readonly List<DateTimeOffset> _heartbeats = [];
    private int _seconds;

    /// <summary>Writes the job through the storage SPI, as a client-mode application sharing the storage would: the node is not woken.</summary>
    [Given(@"^""([^""]+)"" is stored by another application to run at (\S+)$")]
    public async Task GivenStoredByAnotherApplication(string name, string at)
    {
        context.EnsureJobRegistered(name);
        var now = context.Clock.GetUtcNow();
        var due = DateTimeOffset.Parse(at, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
        await context.SharedInMemoryStorage.EnqueueAsync(new NewJob
        {
            Id = JobId.New(context.Clock),
            JobName = name,
            State = JobState.Scheduled,
            CreatedAt = now,
            DueAt = due,
        });
    }

    /// <summary>
    /// Moves the clock one second at a time. Before each move, waits until the node's loop armed its 1-second poll timer at the current time
    /// (after its cycle at that time), so the next move fires that timer, then checks that the cycle refreshed the heartbeat. With a poll
    /// interval longer than 1 second, no cycle would run after a 1-second move and the wait times out.
    /// </summary>
    [When(@"^(\d+) seconds pass, one at a time, with nothing waking the node$")]
    public async Task WhenSecondsPass(int seconds)
    {
        _seconds = seconds;
        var node = await context.EnsureStartedAsync();
        await PolledAsync(node);
        for (var i = 0; i < seconds; i++)
        {
            context.Clock.Advance(TimeSpan.FromSeconds(1));
            await PolledAsync(node);
        }
    }

    [Then(@"^the node's heartbeat was refreshed at every second$")]
    public void ThenTheHeartbeatWasRefreshedAtEverySecond()
    {
        _heartbeats.ShouldBe(Enumerable.Range(0, _heartbeats.Count).Select(i => _heartbeats[0].AddSeconds(i)));
        _heartbeats.Count.ShouldBe(_seconds + 1);
    }

    [Then(@"^""([^""]+)"" started at (\S+)$")]
    public async Task ThenStartedAt(string name, string at)
    {
        var job = (await context.FindLatestJobAsync(name)).ShouldNotBeNull();
        var attempts = await context.JobStorage.GetAttemptsAsync(job.Id);
        attempts.ShouldNotBeEmpty($"{name} never started.");
        attempts[0].StartedAt.ShouldBe(DateTimeOffset.Parse(at, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal));
    }

    private async Task PolledAsync(TestNode node)
    {
        var now = context.Clock.GetUtcNow();
        await context.Clock.TimerAsync(t => t.Due == TimeSpan.FromSeconds(1) && t.ArmedAt == now, $"the node waits for its next poll at {now:O}");
        (await node.Storage.GetNodesAsync()).ShouldHaveSingleItem().LastHeartbeatAt.ShouldBe(now);
        _heartbeats.Add(now);
    }
}
