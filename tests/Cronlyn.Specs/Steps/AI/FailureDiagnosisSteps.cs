using System.Text.Json;
using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Cronlyn.Specs.Steps.AI;

/// <summary>
/// FailureDiagnosis.feature. Failed jobs are written through the storage SPI before the nodes start (no node needed), so a later step can
/// still configure the nodes (an LLM, the MCP server).
/// Contract with the MCP work package: "Given the execution logs contain a connection string with a password" sets <see cref="CronlynTestContext.LastJobId"/>;
/// a "When the logs are ..." step puts the text that left Cronlyn in <see cref="CronlynTestContext.LastResult"/> (a string, or an object serialized to JSON);
/// "Then the password is replaced by ..." checks it.
/// </summary>
[Binding]
public sealed class FailureDiagnosisSteps(CronlynTestContext context)
{
    public const string LoggedPassword = "S3cr3t-P4ss";
    private const string SqlException = "Microsoft.Data.SqlClient.SqlException";
    private const string SqlTimeout = "Execution Timeout Expired. The timeout period elapsed prior to completion of the operation or the server is not responding.";

    [Given(@"^""([^""]+)"" failed (\d+) times with a SqlException timeout$")]
    public async Task GivenFailedWithASqlTimeout(string name, int times)
        => context.LastJobId = await SeedFailedJobAsync(name, times, attempt =>
        [
            $"Syncing invoices from the billing database, batch {attempt}",
            $"Query on dbo.Invoices failed: {SqlTimeout}",
        ]);

    [Given(@"^the execution logs contain a connection string with a password$")]
    public async Task GivenTheLogsContainAPassword()
        => context.LastJobId = await SeedFailedJobAsync("sync-invoices", 1, _ =>
        [
            $"Connecting with Server=sql01;Database=billing;User Id=sync;Password={LoggedPassword};",
        ]);

    [When(@"^I call ""([^""]+)"" for that job$")]
    public async Task WhenICallForThatJob(string tool)
    {
        tool.ShouldBe("explain_failure");
        context.ChatClient?.Then((_, _) => ScriptedChatClient.Respond(ScriptedExplanation));
        var result = await CallToolForThatJobAsync(tool);
        context.LastResult = JsonSerializer.Deserialize<FailureExplanation>(result, McpJson);
    }

    [When(@"^the logs are sent to the model for a diagnosis$")]
    public async Task WhenTheLogsAreSentToTheModel()
    {
        var client = context.EnsureDefaultChatClient();
        client.Then((_, _) => ScriptedChatClient.Respond(ScriptedExplanation));
        var explanation = await ExplainAsync();
        explanation.WrittenByModel.ShouldBeTrue();
        context.LastResult = string.Join('\n', client.Calls.SelectMany(c => c.Messages).Select(m => m.Text));
    }

    [Then(@"^the response contains a summary, the probable cause and suggested fixes$")]
    public void ThenTheResponseContainsAnExplanation()
    {
        var explanation = context.ResultAs<FailureExplanation>();
        explanation.Summary.ShouldNotBeNullOrWhiteSpace();
        explanation.ProbableCause.ShouldNotBeNullOrWhiteSpace();
        explanation.SuggestedFixes.ShouldNotBeEmpty();
    }

    [Then(@"^it references the attempts and log lines it is based on$")]
    public void ThenItReferencesTheAttemptsAndLogLines()
    {
        var explanation = context.ResultAs<FailureExplanation>();
        explanation.WrittenByModel.ShouldBeTrue();
        explanation.Attempts.Select(a => a.Number).ShouldBe([1, 2, 3, 4, 5]);
        explanation.LogLines.Count.ShouldBe(10);

        // The model wrote it from those facts.
        var prompt = string.Join('\n', context.ChatClient!.Calls.Single().Messages.Select(m => m.Text));
        foreach (var a in explanation.Attempts)
        {
            prompt.ShouldContain($"#{a.Number} ", Case.Sensitive);
        }
        prompt.ShouldContain("[9] ", Case.Sensitive);
        prompt.ShouldContain("batch 5", Case.Sensitive);
    }

    [Then(@"^it contains the errors grouped by type, the first and last failure and the retry history$")]
    public void ThenItContainsTheFacts()
    {
        var explanation = context.ResultAs<FailureExplanation>();
        explanation.WrittenByModel.ShouldBeFalse();
        var group = explanation.ErrorGroups.ShouldHaveSingleItem();
        (group.ExceptionType, group.Count).ShouldBe((SqlException, 5));
        explanation.FirstFailureAt.ShouldNotBeNull().ShouldBeLessThan(explanation.LastFailureAt.ShouldNotBeNull());
        explanation.Attempts.Count.ShouldBe(5);
        foreach (var a in explanation.Attempts)
        {
            a.Outcome.ShouldBe(AttemptOutcome.Failed);
        }
    }

    [Then(@"^the password is replaced by ""([^""]+)""$")]
    public void ThenThePasswordIsReplaced(string replacement)
    {
        var text = context.LastResult as string ?? JsonSerializer.Serialize(context.LastResult);
        text.ShouldNotContain(LoggedPassword, Case.Sensitive);
        text.ShouldContain($"Password={replacement}", Case.Sensitive);
    }

    private static readonly string ScriptedExplanation = JsonSerializer.Serialize(new
    {
        summary = "sync-invoices timed out on all 5 attempts (#1 to #5) while querying dbo.Invoices.",
        probableCause = "The invoices query runs longer than the SQL command timeout (log lines [1], [3], [5], [7], [9]).",
        suggestedFixes = new[] { "Add an index on dbo.Invoices for the sync query.", "Raise the command timeout of the sync query." },
    }, JsonSerializerOptions.Web);

    private async Task<FailureExplanation> ExplainAsync()
    {
        var node = await context.EnsureStartedAsync();
        return await node.Services.GetRequiredService<IFailureExplainer>().ExplainAsync(context.LastJobId ?? throw new InvalidOperationException("No job in this scenario."));
    }

    /// <summary>Writes a job whose <paramref name="failures"/> attempts all failed with a SQL timeout, with log lines per attempt, through the storage SPI.</summary>
    private async Task<JobId> SeedFailedJobAsync(string name, int failures, Func<int, string[]> logLines)
    {
        var storage = context.IsStarted ? context.JobStorage : context.Storage is null
            ? context.SharedInMemoryStorage
            : throw new InvalidOperationException("Seed failed jobs before the nodes start, with the default storage.");
        var at = context.Clock.GetUtcNow().AddHours(-1);
        var id = JobId.New(context.Clock);
        await storage.EnqueueAsync(new NewJob { Id = id, JobName = name, State = JobState.Enqueued, CreatedAt = at, DueAt = at });

        for (var attempt = 1; attempt <= failures; attempt++)
        {
            var lease = await storage.TryAcquireAsync(new AcquireRequest { NodeId = "node-1", Queues = ["default"], JobNames = [name], Now = at })
                ?? throw new InvalidOperationException($"Attempt {attempt} of {name} could not be claimed.");
            await storage.AppendLogsAsync(
            [
                .. logLines(attempt).Select((line, i) => new ExecutionLogEntry
                {
                    JobId = id,
                    Attempt = lease.Attempt,
                    Timestamp = at.AddSeconds(i),
                    Level = i == 0 ? LogLevel.Information : LogLevel.Error,
                    Message = line,
                }),
            ]);

            var finished = at.AddSeconds(30);
            var last = attempt == failures;
            await storage.CompleteAttemptAsync(lease, new AttemptCompletion
            {
                Outcome = AttemptOutcome.Failed,
                NewState = last ? JobState.DeadLettered : JobState.Scheduled,
                FinishedAt = finished,
                NextDueAt = last ? null : finished.AddSeconds(1 << attempt),
                ExceptionType = SqlException,
                ExceptionMessage = SqlTimeout,
                ExceptionDetails = $"{SqlException}: {SqlTimeout}",
            });
            at = finished.AddSeconds(1 << attempt);
        }

        return id;
    }

    [When(@"^the logs are returned by ""get_execution_logs""$")]
    public async Task WhenTheLogsAreReturnedByGetExecutionLogs()
        => context.LastResult = await CallToolForThatJobAsync("get_execution_logs");

    private async Task<string> CallToolForThatJobAsync(string tool)
    {
        var result = await context.CallMcpToolAsync(tool, new Dictionary<string, object?> { ["jobId"] = context.LastJobId!.Value.ToString() });
        var text = result.StructuredContent?.GetRawText() ?? string.Join('\n', result.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().Select(t => t.Text));
        result.IsError.ShouldNotBe(true, text);
        return text;
    }

    private static readonly JsonSerializerOptions McpJson = new(JsonSerializerOptions.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
}
