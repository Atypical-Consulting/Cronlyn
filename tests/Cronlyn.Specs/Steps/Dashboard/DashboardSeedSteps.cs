using System.Globalization;
using Cronlyn.Storage;

namespace Cronlyn.Specs.Steps.Dashboard;

/// <summary>
/// Executions written straight into the storage with exact times and durations, shared by the job page and the execution sheet features:
/// before the node starts they go to the shared in-memory storage it starts on, after it to the node's storage.
/// </summary>
[Binding]
public sealed class DashboardSeedSteps(CronlynTestContext context)
{
    // The newest's duration is captured with its words, because Reqnroll drops unmatched groups.
    [Given(@"^""([^""]+)"" has (\d+) succeeded executions, one per hour until (\S+), (the newest lasting \d+ s and the others|each lasting) (\d+) s$")]
    public async Task GivenHasHourlyExecutions(string name, int count, string until, string newestPart, int seconds)
    {
        var last = CronlynTestContext.ParseTime(until);
        var newest = newestPart.StartsWith("the newest", StringComparison.Ordinal) ? int.Parse(newestPart.Split(' ')[3], CultureInfo.InvariantCulture) : seconds;
        for (var i = count - 1; i >= 0; i--)
        {
            var duration = i == 0 ? newest : seconds;
            await SeedAsync(context, name, JobState.Succeeded, last.AddHours(-i), TimeSpan.FromSeconds(duration), "default");
        }
    }

    /// <summary>The storage the dashboard reads: the shared in-memory one until the node starts on it.</summary>
    internal static IJobStorage Storage(CronlynTestContext context) => context.IsStarted ? context.JobStorage : context.SharedInMemoryStorage;

    /// <summary>
    /// Stores an execution created at <paramref name="createdAt"/> that ran for <paramref name="duration"/> and ended in <paramref name="state"/>
    /// (Skipped and Enqueued ones never ran).
    /// </summary>
    internal static async Task<JobId> SeedAsync(
        CronlynTestContext context, string name, JobState state, DateTimeOffset createdAt, TimeSpan duration, string queue, string? error = null)
    {
        var storage = Storage(context);
        var id = new JobId(Guid.CreateVersion7(createdAt));
        var ran = state is not (JobState.Skipped or JobState.Enqueued);
        await storage.EnqueueAsync(new NewJob { Id = id, JobName = name, Queue = queue, State = ran ? JobState.Enqueued : state, CreatedAt = createdAt, DueAt = createdAt });
        if (!ran)
        {
            return id;
        }

        var lease = await storage.TryAcquireAsync(new AcquireRequest { NodeId = "seed", Queues = [queue], JobNames = [name], Now = createdAt })
            ?? throw new InvalidOperationException($"The seeded execution of '{name}' was not acquired.");
        await storage.CompleteAttemptAsync(lease, new AttemptCompletion
        {
            Outcome = state == JobState.Succeeded ? AttemptOutcome.Succeeded : AttemptOutcome.Failed,
            NewState = state,
            FinishedAt = createdAt + duration,
            ExceptionType = error is null ? null : "System.InvalidOperationException",
            ExceptionMessage = error,
        });
        return id;
    }
}
