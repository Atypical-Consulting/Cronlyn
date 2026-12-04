using Cronlyn.Storage;
using Microsoft.Extensions.Logging;

namespace Cronlyn.Tests;

/// <summary>docs/mcp.md "Failure diagnosis": the rule-based explanation, built from the retry history, with secrets redacted.</summary>
public class FailureExplainerTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);

    private const string Password = "Zq81mXv4Lp0w";

    /// <summary>A job that failed with these exceptions (null type: timed out), each attempt logging and throwing the database password.</summary>
    private static async Task<FailureExplanation> ExplainAsync(bool succeedsAtTheEnd, params (string? Type, string Message)[] failures)
    {
        var storage = new InMemoryJobStorage();
        var id = JobId.New(TimeProvider.System);
        await storage.EnqueueAsync(new NewJob { Id = id, JobName = "sync-invoices", State = JobState.Enqueued, CreatedAt = T0, DueAt = T0 });
        var at = T0;
        foreach (var (type, message) in failures)
        {
            var lease = (await storage.TryAcquireAsync(new AcquireRequest { NodeId = "n", Queues = ["default"], JobNames = ["sync-invoices"], Now = at }))!;
            await storage.AppendLogsAsync([new ExecutionLogEntry { JobId = id, Attempt = lease.Attempt, Timestamp = at, Level = LogLevel.Error, Message = $"connecting with Password={Password}" }]);
            at = at.AddMinutes(1);
            await storage.CompleteAttemptAsync(lease, new AttemptCompletion
            {
                Outcome = type is null ? AttemptOutcome.TimedOut : AttemptOutcome.Failed, NewState = JobState.Scheduled, NextDueAt = at, FinishedAt = at,
                ExceptionType = type ?? "System.OperationCanceledException", ExceptionMessage = $"{message} (Server=db;Pwd={Password})",
            });
        }

        if (succeedsAtTheEnd)
        {
            var lease = (await storage.TryAcquireAsync(new AcquireRequest { NodeId = "n", Queues = ["default"], JobNames = ["sync-invoices"], Now = at }))!;
            await storage.CompleteAttemptAsync(lease, new AttemptCompletion { Outcome = AttemptOutcome.Succeeded, NewState = JobState.Succeeded, FinishedAt = at });
        }

        var explanation = await new RuleBasedFailureExplainer(storage, new SecretRedactor([])).ExplainAsync(id);
        string[] texts = [explanation.Summary, explanation.ProbableCause, .. explanation.LogLines, .. explanation.ErrorGroups.Select(g => g.SampleMessage ?? "")];
        texts.ShouldAllBe(t => !t.Contains(Password));
        return explanation;
    }

    [Fact]
    public async Task The_explanation_groups_the_failures_by_exception_most_frequent_first()
    {
        var explanation = await ExplainAsync(false,
            ("System.Net.Http.HttpRequestException", "connection refused"), ("Microsoft.Data.SqlClient.SqlException", "deadlock"),
            ("Microsoft.Data.SqlClient.SqlException", "deadlock"), (null, "timeout expired"));

        explanation.ErrorGroups.Select(g => (g.ExceptionType, g.Count)).First().ShouldBe(("Microsoft.Data.SqlClient.SqlException", 2));
        explanation.ErrorGroups.ToDictionary(g => g.ExceptionType, g => g.Count)
            .ShouldBe(new Dictionary<string, int> { ["Microsoft.Data.SqlClient.SqlException"] = 2, ["System.Net.Http.HttpRequestException"] = 1, ["TimedOut"] = 1 }, ignoreOrder: true);
        explanation.Summary.ShouldStartWith("'sync-invoices' failed 4 of 4 attempts and is Scheduled.");
        explanation.Summary.ShouldContain("Last error: System.OperationCanceledException: timeout expired");
        explanation.ProbableCause.ShouldStartWith("Microsoft.Data.SqlClient.SqlException on 2 of 4 failed attempts: ");
        (explanation.FirstFailureAt, explanation.LastFailureAt).ShouldBe((T0.AddMinutes(1), T0.AddMinutes(4)));
        (explanation.LogLines.Count, explanation.Attempts.Count).ShouldBe((4, 4));
        explanation.SuggestedFixes.ShouldNotContain(f => f.Contains("raise its timeout"));
        explanation.SuggestedFixes.ShouldNotContain(f => f.Contains("remote service is reachable"));
        explanation.SuggestedFixes[^1].ShouldContain("RetryAsync");
    }

    [Fact]
    public async Task Timeouts_and_unreachable_services_get_their_own_fixes()
    {
        var timeouts = await ExplainAsync(true, (null, "boom"), (null, "boom"), ("System.InvalidOperationException", "boom"));
        timeouts.Summary.ShouldStartWith("'sync-invoices' failed 3 of 4 attempts and is Succeeded.");
        timeouts.ErrorGroups[0].ShouldSatisfyAllConditions(g => g.ExceptionType.ShouldBe("TimedOut"), g => g.Count.ShouldBe(2));
        timeouts.SuggestedFixes.ShouldContain(f => f.Contains("raise its timeout"));

        var http = await ExplainAsync(false, ("System.Net.Http.HttpRequestException", "connection refused"));
        http.SuggestedFixes.ShouldContain(f => f.Contains("remote service is reachable"));
        http.SuggestedFixes.ShouldNotContain(f => f.Contains("raise its timeout"));
    }

    [Fact]
    public async Task A_job_without_failures_says_so()
    {
        var storage = new InMemoryJobStorage();
        var id = JobId.New(TimeProvider.System);
        await storage.EnqueueAsync(new NewJob { Id = id, JobName = "report", State = JobState.Enqueued, CreatedAt = T0, DueAt = T0 });
        var explanation = await new RuleBasedFailureExplainer(storage, new SecretRedactor([])).ExplainAsync(id);
        explanation.Summary.ShouldBe("'report' has no failed attempt; it is Enqueued.");
        explanation.ProbableCause.ShouldBe("No failure recorded.");
        explanation.SuggestedFixes.ShouldHaveSingleItem();
        explanation.FirstFailureAt.ShouldBeNull();
        await Should.ThrowAsync<InvalidOperationException>(() => new RuleBasedFailureExplainer(storage, new SecretRedactor([])).ExplainAsync(JobId.New(TimeProvider.System)));
    }
}
