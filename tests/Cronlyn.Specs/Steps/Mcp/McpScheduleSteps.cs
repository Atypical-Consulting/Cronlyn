using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cronlyn.Mcp;
using Cronlyn.Storage;
using ModelContextProtocol.Protocol;

namespace Cronlyn.Specs.Steps.Mcp;

/// <summary>
/// MCPServer.feature: <c>schedule_job</c> with a <c>schedule</c> and a <c>recurringJobName</c> (created, unchanged, dry run with calendars,
/// conflicts, unknown members). Scoped to the feature: RecurringJobs.feature has steps with the same text that run without MCP.
/// </summary>
[Binding]
[Scope(Feature = "MCP server")]
public sealed class McpScheduleSteps(CronlynTestContext context)
{
    private IJobStorage Storage => context.IsStarted ? context.JobStorage : context.SharedInMemoryStorage;

    [Given(@"^the calendar ""([^""]+)"" holds (\S+) and (\S+)$")]
    public void GivenTheCalendarHolds(string calendar, string first, string second)
    {
        DateOnly[] dates = [DateOnly.Parse(first, CultureInfo.InvariantCulture), DateOnly.Parse(second, CultureInfo.InvariantCulture)];
        context.CronlynConfiguration.Add(c => c.AddCalendar(calendar, dates));
        context.McpCronlynConfiguration.Add(c => c.AddCalendar(calendar, dates));
    }

    [Given(@"^the recurring job ""([^""]+)"" runs ""([^""]+)"" with cron ""([^""]+)""$")]
    public async Task GivenTheRecurringJobRuns(string name, string jobName, string cron)
    {
        context.EnsureJobRegistered(jobName);
        var now = context.Clock.GetUtcNow();
        var schedule = new RecurringSchedule { Cron = cron };
        var job = new RecurringJob
        {
            Name = name,
            JobName = jobName,
            Schedule = schedule,
            Source = RecurringJobSource.Runtime,
            CreatedAt = now,
            UpdatedAt = now,
            NextDueAt = Engine.ScheduleMath.Next(name, schedule, now),
        };
        (await Storage.SaveRecurringJobAsync(new RecurringJobWrite { Job = job, ExpectedRevision = 0 })).ShouldBeTrue();
    }

    [When(@"^the agent calls ""schedule_job"" for ""([^""]+)"" with the recurring job name ""([^""]+)"", the schedule (\{.*\}) and the payload (\{.*\})$")]
    public Task WhenTheAgentSchedulesWithNameAndPayload(string jobName, string recurringJobName, string schedule, string payload)
        => ScheduleAsync(jobName, schedule, recurringJobName, payload);

    [When(@"^the agent calls ""schedule_job"" for ""([^""]+)"" with the recurring job name ""([^""]+)"" and the schedule (\{.*\})$")]
    public Task WhenTheAgentSchedulesWithName(string jobName, string recurringJobName, string schedule)
        => ScheduleAsync(jobName, schedule, recurringJobName);

    [When(@"^the agent calls ""schedule_job"" for ""([^""]+)"" with the schedule (\{.*?\})( and dryRun=true|)$")]
    public Task WhenTheAgentSchedules(string jobName, string schedule, string dryRun)
        => ScheduleAsync(jobName, schedule, dryRun: dryRun.Length > 0);

    [Then(@"^the response says ""([^""]+)""$")]
    public void ThenTheResponseSays(string change)
        => ((string?)Structured()["change"]).ShouldBe(change);

    [Then(@"^the recurring job ""([^""]+)"" runs ""([^""]+)"" every (\d+) minutes with the payload (\{.*\})$")]
    public async Task ThenTheRecurringJobRunsEvery(string name, string jobName, int minutes, string payload)
    {
        var job = (await Storage.GetRecurringJobAsync(name)).ShouldNotBeNull();
        (job.JobName, job.Schedule.Cron, job.Schedule.Interval).ShouldBe((jobName, null, TimeSpan.FromMinutes(minutes)));
        JsonNode.DeepEquals(JsonNode.Parse(job.Payload!), JsonNode.Parse(payload)).ShouldBeTrue(job.Payload);
    }

    [Then(@"^the recurring job ""([^""]+)"" still runs ""([^""]+)""$")]
    public async Task ThenTheRecurringJobStillRuns(string name, string jobName)
        => (await Storage.GetRecurringJobAsync(name)).ShouldNotBeNull().JobName.ShouldBe(jobName);

    [Then(@"^the response lists the occurrences (.+)$")]
    public void ThenTheResponseListsTheOccurrences(string list)
    {
        var expected = list.Replace(" and ", ", ", StringComparison.Ordinal).Split(", ").Select(CronlynTestContext.ParseTime).ToList();
        var response = Structured();
        response["valid"]!.GetValue<bool>().ShouldBeTrue(response.ToJsonString());
        response["nextOccurrences"]!.AsArray().Select(o => o!.GetValue<DateTimeOffset>()).ShouldBe(expected);
    }

    private async Task ScheduleAsync(string jobName, string schedule, string? recurringJobName = null, string? payload = null, bool dryRun = false)
    {
        if (!context.IsStarted)
        {
            context.EnsureJobRegistered(jobName);
        }

        var arguments = new Dictionary<string, object?> { ["jobName"] = jobName, ["schedule"] = JsonSerializer.Deserialize<JsonElement>(schedule) };
        if (recurringJobName is not null)
        {
            arguments["recurringJobName"] = recurringJobName;
        }

        if (payload is not null)
        {
            arguments["payload"] = JsonSerializer.Deserialize<JsonElement>(payload);
        }

        if (dryRun)
        {
            arguments["dryRun"] = true;
        }

        context.LastResult = await context.CallMcpToolAsync(McpToolNames.ScheduleJob, arguments);
    }

    private JsonObject Structured()
    {
        var result = context.ResultAs<CallToolResult>();
        var text = string.Join("\n", result.Content.OfType<TextContentBlock>().Select(t => t.Text));
        result.IsError.ShouldNotBe(true, text);
        return JsonNode.Parse(result.StructuredContent?.GetRawText() ?? text)!.AsObject();
    }
}
