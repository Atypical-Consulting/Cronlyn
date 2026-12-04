using Cronlyn.Storage;
using Microsoft.Extensions.Logging;

namespace Cronlyn.Properties;

/// <summary>docs/mcp.md "Failure diagnosis": the rule-based explanation, built from the retry history, with secrets redacted.</summary>
public class FailureExplainerProperties
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);

    private static readonly Gen<(string Type, string Message, bool TimedOut)> Failures = Gen.Select(
        Gen.OneOf("System.TimeoutException", "System.Net.Http.HttpRequestException", "Microsoft.Data.SqlClient.SqlException", "System.InvalidOperationException"),
        Gen.OneOf("boom", "timeout expired", "connection refused", "deadlock"),
        Gen.Int[0, 4],
        (type, message, timedOut) => (type, message, timedOut == 0));

    [Fact]
    public async Task The_explanation_groups_the_failures_and_never_shows_a_secret() =>
        await Gen.Select(Failures.Array[1, 6], Gen.String[Gen.Char.AlphaNumeric, 12, 20], Gen.Bool).SampleAsync(async (failures, password, succeedsAtTheEnd) =>
        {
            var storage = new InMemoryJobStorage();
            var id = JobId.New(TimeProvider.System);
            await storage.EnqueueAsync(new NewJob { Id = id, JobName = "sync-invoices", State = JobState.Enqueued, CreatedAt = T0, DueAt = T0 });
            var at = T0;
            foreach (var (type, message, timedOut) in failures)
            {
                var lease = (await storage.TryAcquireAsync(new AcquireRequest { NodeId = "n", Queues = ["default"], JobNames = ["sync-invoices"], Now = at }))!;
                await storage.AppendLogsAsync([new ExecutionLogEntry { JobId = id, Attempt = lease.Attempt, Timestamp = at, Level = LogLevel.Error, Message = $"connecting with Password={password}" }]);
                at = at.AddMinutes(1);
                await storage.CompleteAttemptAsync(lease, new AttemptCompletion
                {
                    Outcome = timedOut ? AttemptOutcome.TimedOut : AttemptOutcome.Failed,
                    NewState = JobState.Scheduled,
                    NextDueAt = at,
                    FinishedAt = at,
                    ExceptionType = type,
                    ExceptionMessage = $"{message} (Server=db;Pwd={password})",
                });
            }

            if (succeedsAtTheEnd)
            {
                var lease = (await storage.TryAcquireAsync(new AcquireRequest { NodeId = "n", Queues = ["default"], JobNames = ["sync-invoices"], Now = at }))!;
                await storage.CompleteAttemptAsync(lease, new AttemptCompletion { Outcome = AttemptOutcome.Succeeded, NewState = JobState.Succeeded, FinishedAt = at });
            }

            var explanation = await new RuleBasedFailureExplainer(storage, new SecretRedactor([])).ExplainAsync(id);

            string[] texts = [explanation.Summary, explanation.ProbableCause, .. explanation.LogLines, .. explanation.ErrorGroups.Select(g => g.SampleMessage ?? "")];
            texts.ShouldAllBe(t => !t.Contains(password));
            explanation.LogLines.Count.ShouldBe(failures.Length);

            var groups = failures.GroupBy(f => f.TimedOut ? "TimedOut" : f.Type).ToDictionary(g => g.Key, g => g.Count());
            explanation.ErrorGroups.ToDictionary(g => g.ExceptionType, g => g.Count).ShouldBe(groups, ignoreOrder: true);
            explanation.ErrorGroups.Select(g => g.Count).ShouldBeInOrder(SortDirection.Descending);
            explanation.ErrorGroups[0].Count.ShouldBe(groups.Values.Max());
            explanation.Summary.ShouldStartWith($"'sync-invoices' failed {failures.Length} of {failures.Length + (succeedsAtTheEnd ? 1 : 0)} attempts and is {(succeedsAtTheEnd ? "Succeeded" : "Scheduled")}.");
            explanation.Summary.ShouldContain($"Last error: {failures[^1].Type}: {failures[^1].Message}");
            explanation.ProbableCause.ShouldStartWith($"{explanation.ErrorGroups[0].ExceptionType} on {explanation.ErrorGroups[0].Count} of {failures.Length} failed attempts: ");
            (explanation.FirstFailureAt, explanation.LastFailureAt).ShouldBe((T0.AddMinutes(1), T0.AddMinutes(failures.Length)));
            explanation.Attempts.Count.ShouldBe(failures.Length + (succeedsAtTheEnd ? 1 : 0));

            var text = string.Join(" ", explanation.ErrorGroups[0].ExceptionType, explanation.ErrorGroups[0].SampleMessage);
            explanation.SuggestedFixes.Any(f => f.Contains("raise its timeout", StringComparison.Ordinal)).ShouldBe(text.Contains("timeout", StringComparison.OrdinalIgnoreCase) || text.Contains("TimedOut", StringComparison.Ordinal));
            explanation.SuggestedFixes.Any(f => f.Contains("remote service is reachable", StringComparison.Ordinal)).ShouldBe(text.Contains("Http", StringComparison.Ordinal) || text.Contains("Socket", StringComparison.Ordinal));
            explanation.SuggestedFixes[^1].ShouldContain("RetryAsync");
        }, iter: 60);
}
