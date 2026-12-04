using System.Globalization;

namespace Cronlyn.Specs.Steps.Shared;

/// <summary>Shared: registering, enqueuing and running test jobs. See STEPS.md.</summary>
[Binding]
public sealed class JobSteps(CronlynTestContext context)
{
    // Optional parts are captured as a whole (possibly empty), because Reqnroll drops unmatched groups.
    [Given(@"^""([^""]+)"" runs with cron ""([^""]+)""((?: in time zone ""[^""]+"")?)((?: on every node)?)$")]
    public void GivenRunsWithCron(string name, string cron, string timeZonePart, string onEveryNode)
    {
        // "on every node": every node is built with the same registrations.
        var timeZone = timeZonePart.Length == 0 ? null : timeZonePart.Split('"')[1];
        context.RegisterJob(name, job => job.RunOn(cron, timeZone));
    }

    [When(@"^""([^""]+)"" is enqueued$")]
    public async Task WhenIsEnqueued(string name)
    {
        context.LastResult = await context.EnqueueAsync(name);
        await context.WaitUntilIdleAsync();
    }

    [When(@"^a job is enqueued$")]
    public async Task WhenAJobIsEnqueued()
    {
        if (context.EnqueueOverride is { } enqueue)
        {
            context.LastJobId = await enqueue();
            return;
        }

        await WhenIsEnqueued(CronlynTestContext.DefaultJobName);
    }

    /// <summary>Runs the job the scenario set up: enqueues <see cref="CronlynTestContext.DefaultJobName"/> unless a Given already stored a job (<see cref="CronlynTestContext.LastJobId"/>).</summary>
    [When(@"^the job runs$")]
    public async Task WhenTheJobRuns()
    {
        if (context.LastJobId is null)
        {
            var name = context.RegisteredJobNames.Count == 1 ? context.RegisteredJobNames.First() : CronlynTestContext.DefaultJobName;
            await context.EnqueueAsync(name);
        }

        await context.WaitUntilIdleAsync();
    }

    /// <summary>
    /// If no job of that name exists yet: registers it with <c>Exponential(attempts, 1s, no jitter)</c>, makes every run throw and enqueues it.
    /// Otherwise (for example a chain child): makes its runs throw. Then drives the clock until the job is dead-lettered.
    /// </summary>
    [Given(@"^""([^""]+)"" is dead-lettered((?: after \d+ attempts)?)$")]
    [When(@"^""([^""]+)"" is dead-lettered((?: after \d+ attempts)?)$")]
    public async Task GivenIsDeadLettered(string name, string attemptsPart)
    {
        var count = attemptsPart.Length == 0 ? 1 : int.Parse(attemptsPart.Split(' ')[2], CultureInfo.InvariantCulture);
        context.Runs.Throw(name, () => new InvalidOperationException($"Simulated failure of '{name}'."));

        var existing = context.IsStarted ? await context.FindLatestJobAsync(name) : null;
        if (existing is null)
        {
            if (!context.IsStarted)
            {
                context.RegisterJob(name, job => job.Retry = RetryPolicy.Exponential(count, TimeSpan.FromSeconds(1)));
            }

            await context.EnqueueAsync(name);
        }
        else
        {
            context.LastJobId = existing.Id;
        }

        await context.RunPendingAsync();
        var job = await context.Scheduler.GetJobAsync(context.LastJobId!.Value);
        Assert.Equal(JobState.DeadLettered, job?.State);
        context.DeadLetteredAttemptCount = job!.Attempt;
    }
}
