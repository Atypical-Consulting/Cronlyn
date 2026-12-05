using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Cronlyn.Specs.Steps.Core;

/// <summary>CORE: debounce, rate limits, queue pause, holiday calendars, backfill and "why didn't this job run?" (ExecutionAndReliability, Scheduling).</summary>
[Binding]
public sealed class OperationsSteps(CronlynTestContext context, CoreState state)
{
    // ------------------------------------------------------------ debounce

    [Given(@"^""([^""]+)"" was scheduled in (\d+) seconds with payload (\{.*\}) and debounce key ""([^""]+)""$")]
    public async Task GivenScheduledWithDebounce(string name, int seconds, string payload, string key)
        => state.FirstJobId = await ScheduleWithDebounceAsync(name, seconds, payload, key);

    [Given(@"^""([^""]+)"" is running with payload (\{.*\}) and debounce key ""([^""]+)""$")]
    public async Task GivenRunningWithDebounce(string name, string payload, string key)
    {
        var gate = new TaskCompletionSource();
        context.Runs.SetBehaviour(name, run => run.BlockOn(gate.Task));
        state.FirstJobId = await context.EnqueueAsync(name, JsonNode.Parse(payload)!.AsObject(), new EnqueueOptions { IdempotencyKey = key, Debounce = true });
        await context.Runs.WaitForRunAsync(r => r.JobId == state.FirstJobId);
    }

    [When(@"^""([^""]+)"" is scheduled in (\d+) seconds with payload (\{.*\}) and debounce key ""([^""]+)"", (\d+) seconds later$")]
    public async Task WhenScheduledAgainWithDebounce(string name, int seconds, string payload, string key, int later)
    {
        context.SetCurrentTime(context.Clock.GetUtcNow().AddSeconds(later));
        context.LastResult = await ScheduleWithDebounceAsync(name, seconds, payload, key);
    }

    [Then(@"^""([^""]+)"" has run (\d+) times?, with payload (\{.*\})$")]
    public void ThenHasRunWithPayload(string name, int times, string payload)
    {
        var runs = context.Runs.Of(name);
        runs.Count.ShouldBe(times);
        runs.ShouldAllBe(r => JsonNode.DeepEquals(r.Payload, JsonNode.Parse(payload)));
    }

    [Then(@"^the call returns a new job, due in (\d+) seconds with payload (\{.*\})$")]
    public async Task ThenTheCallReturnsANewJob(int seconds, string payload)
    {
        var id = context.ResultAs<JobId>();
        id.ShouldNotBe(state.FirstJobId);
        var job = await context.Scheduler.GetJobAsync(id);
        (job!.State, job.DueAt).ShouldBe((JobState.Scheduled, context.Clock.GetUtcNow().AddSeconds(seconds)));
        JsonNode.DeepEquals(JsonNode.Parse(job.Payload!), JsonNode.Parse(payload)).ShouldBeTrue();
    }

    // ------------------------------------------------------------ rate limits

    [Given(@"^""([^""]+)"" is limited to (\d+) executions? per minute$")]
    public void GivenARateLimit(string name, int executions)
        => context.RegisterJob(name, job => job.RateLimit(executions, TimeSpan.FromMinutes(1)));

    [Given(@"^""([^""]+)"" is limited to (\d+) executions? per minute per customer$")]
    public void GivenARateLimitPerCustomer(string name, int executions)
        => context.RegisterJob(name, job => job.RateLimitKey(p => p!["customerId"]!.ToString()).RateLimit(executions, TimeSpan.FromMinutes(1)));

    [When(@"^""([^""]+)"" is enqueued (\d+) times$")]
    public async Task WhenEnqueuedTimes(string name, int times)
    {
        for (var i = 0; i < times; i++)
        {
            await context.EnqueueAsync(name, new JsonObject { ["index"] = i });
        }

        await context.WaitUntilIdleAsync();
    }

    [When(@"^""([^""]+)"" is enqueued for customers (\d+), (\d+) and (\d+)$")]
    public async Task WhenEnqueuedForCustomers(string name, int first, int second, int third)
    {
        foreach (var customer in new[] { first, second, third })
        {
            await context.EnqueueAsync(name, new JsonObject { ["customerId"] = customer });
        }

        await context.WaitUntilIdleAsync();
    }

    [Then(@"^""([^""]+)"" has run (\d+) times, for customers (\d+) and (\d+)$")]
    public void ThenHasRunForCustomers(string name, int times, int first, int second)
    {
        var runs = context.Runs.Of(name);
        runs.Count.ShouldBe(times);
        runs.Select(r => (int)r.Payload!["customerId"]!).Order().ShouldBe(new[] { first, second }.Order());
    }

    [Then(@"^one ""([^""]+)"" job waits until (\S+), with a throttled attempt that does not count toward retries$")]
    public async Task ThenOneJobWaits(string name, string until)
    {
        // Jobs enqueued at the same instant are claimed in any order: whichever came last in its window waits.
        var waiting = (await context.Scheduler.GetExecutionsAsync(name)).Where(j => j.State != JobState.Succeeded).ToList();
        waiting.Count.ShouldBe(1);
        (waiting[0].State, waiting[0].DueAt).ShouldBe((JobState.Scheduled, CronlynTestContext.ParseTime(until)));
        var attempt = (await context.JobStorage.GetAttemptsAsync(waiting[0].Id)).ShouldHaveSingleItem();
        (attempt.Outcome, attempt.CountsTowardRetries, attempt.Metadata["cronlyn.throttled"]).ShouldBe((AttemptOutcome.Throttled, false, "rate-limit"));
    }

    // ------------------------------------------------------------ queue pause

    [Given(@"^""([^""]+)"" runs on the queue ""([^""]+)""$")]
    public void GivenRunsOnTheQueue(string name, string queue)
    {
        if (name == CronlynTestContext.SummarizeTicketJobName)
        {
            // The LLM job of DashboardLlmUsage.feature.
            context.RegisterSummarizeTicket(job => job.Queue = queue);
            return;
        }

        context.RegisterJob(name, job => job.Queue = queue);
    }

    [When(@"^I pause the queue ""([^""]+)""$")]
    public async Task WhenIPauseTheQueue(string queue)
    {
        await context.EnsureStartedAsync();
        await context.Scheduler.PauseQueueAsync(queue);
        context.ExpectedAudit = ("pause-queue", queue);
    }

    [When(@"^I resume the queue ""([^""]+)""$")]
    public async Task WhenIResumeTheQueue(string queue)
    {
        await context.Scheduler.ResumeQueueAsync(queue);
        await context.WaitUntilIdleAsync();
    }

    [Then(@"^the queue ""([^""]+)"" is paused$")]
    public async Task ThenTheQueueIsPaused(string queue)
    {
        (await (await context.EnsureStartedAsync()).Scheduler.GetQueuesAsync()).ShouldContain(q => q.Name == queue && q.IsPaused);
    }

    private async Task<JobId> ScheduleWithDebounceAsync(string name, int seconds, string payload, string key)
    {
        context.EnsureJobRegistered(name);
        await context.EnsureStartedAsync();
        var id = await context.Scheduler.ScheduleAsync(
            name, JsonSerializer.SerializeToElement(JsonNode.Parse(payload)), context.Clock.GetUtcNow().AddSeconds(seconds),
            new EnqueueOptions { IdempotencyKey = key, Debounce = true });
        context.LastJobId = id;
        await context.WaitUntilIdleAsync();
        return id;
    }

    [Then(@"^the occurrence of (\S+) is recorded as Skipped with the reason ""([^""]+)""$")]
    public async Task ThenTheOccurrenceIsSkipped(string date, string reason)
    {
        // A date names the occurrence's UTC day; an instant names the occurrence itself.
        var name = context.RegisteredJobNames.Single();
        var skipped = (await context.Scheduler.GetExecutionsAsync(name)).Where(j => j.State == JobState.Skipped).ToList();
        var job = date.Contains('T', StringComparison.Ordinal)
            ? skipped.Where(j => j.DueAt == CronlynTestContext.ParseTime(date)).ShouldHaveSingleItem()
            : skipped.Where(j => DateOnly.FromDateTime(j.DueAt.UtcDateTime) == DateOnly.Parse(date, CultureInfo.InvariantCulture)).ShouldHaveSingleItem();
        (job.RecurringJobName, job.Metadata["cronlyn.skip_reason"]).ShouldBe((name, reason));
    }

    [When(@"^the application tries to start$")]
    public async Task WhenTheApplicationTriesToStart()
            => context.LastResult = await Should.ThrowAsync<CronlynException>(() => context.EnsureStartedAsync());

    [Then(@"^the start fails with a message naming the calendar ""([^""]+)""$")]
    public void ThenTheStartFails(string calendar)
            => context.ResultAs<CronlynException>().Message.ShouldContain($"calendar '{calendar}'");

    [Given(@"^the calendar ""([^""]+)"" holds (\S+) and (\S+)$")]
    public void GivenTheCalendarHolds(string calendar, string first, string second)
            => context.CronlynConfiguration.Add(c => c.AddCalendar(calendar, [DateOnly.Parse(first, CultureInfo.InvariantCulture), DateOnly.Parse(second, CultureInfo.InvariantCulture)]));

    [Given(@"^""([^""]+)"" runs with cron ""([^""]+)""((?: in time zone ""[^""]+"")?), except on (the dates of ""[^""]+""|\d{4}-\d\d-\d\d)$")]
    public void GivenRunsWithCronExcept(string name, string cron, string timeZonePart, string skipped)
    {
        // Optional parts are captured as a whole, because Reqnroll drops unmatched groups.
        var timeZone = timeZonePart.Length == 0 ? null : timeZonePart.Split('"')[1];
        context.RegisterJob(name, job =>
        {
            job.RunOn(cron, timeZone);
            if (skipped.StartsWith("the dates of", StringComparison.Ordinal))
            {
                job.SkipOn(skipped.Split('"')[1]);
            }
            else
            {
                job.SkipOn(DateOnly.Parse(skipped, CultureInfo.InvariantCulture));
            }
        });
    }

    // ------------------------------------------------------------ backfill

    [Given(@"^""([^""]+)"" already has an execution for the occurrence of (\S+)$")]
    public async Task GivenAlreadyHasAnExecution(string name, string occurrence)
    {
        var at = CronlynTestContext.ParseTime(occurrence);
        await (await context.EnsureStartedAsync()).Scheduler.BackfillAsync(name, at, at);
        await context.WaitUntilIdleAsync();
    }

    [When(@"^I (backfill|preview a backfill of) ""([^""]+)"" from (\S+) to (\S+)$")]
    public async Task WhenIBackfill(string mode, string name, string first, string last)
    {
        var scheduler = (await context.EnsureStartedAsync()).Scheduler;
        try
        {
            context.LastResult = await scheduler.BackfillAsync(
                name, CronlynTestContext.ParseTime(first), CronlynTestContext.ParseTime(last), dryRun: mode != "backfill");
        }
        catch (CronlynException exception)
        {
            context.LastResult = exception;
        }

        await context.WaitUntilIdleAsync();
    }

    [Then(@"^the backfill lists (\d+) occurrences and creates (\d+) executions$")]
    public void ThenTheBackfillLists(int occurrences, int created)
    {
        var result = context.ResultAs<BackfillResult>();
        (result.Occurrences.Count, result.Created).ShouldBe((occurrences, created));
    }

    [Then(@"^the backfill lists the occurrences (.+)$")]
    public void ThenTheBackfillListsTheOccurrences(string list)
    {
        var expected = RecurringJobSteps.ParseList(list);
        var occurrences = context.ResultAs<BackfillResult>().Occurrences;
        occurrences.ShouldBe(expected);
        occurrences.Select(o => o.Offset).ShouldBe(expected.Select(e => e.Offset)); // in the schedule's local time
    }

    [Then(@"^the backfill is refused with code ""([^""]+)""$")]
    public void ThenTheBackfillIsRefused(string code) => context.ResultAs<CronlynException>().Code.ShouldBe(code);

    [Then(@"^""([^""]+)"" has one execution for each occurrence: (\d\d:\d\d), (\d\d:\d\d), (\d\d:\d\d) and (\d\d:\d\d)$")]
    public async Task ThenHasOneExecutionPerOccurrence(string name, string first, string second, string third, string fourth)
    {
        var day = context.Clock.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var expected = new[] { first, second, third, fourth }.Select(t => $"{name}@{day}T{t}:00.0000000Z");
        var executions = await (await context.EnsureStartedAsync()).Scheduler.GetExecutionsAsync(name);
        executions.Select(e => e.OccurrenceKey).Order(StringComparer.Ordinal).ShouldBe(expected);
    }

    [Then(@"^""([^""]+)"" has no execution$")]
    public async Task ThenHasNoExecution(string name)
        => (await (await context.EnsureStartedAsync()).Scheduler.GetExecutionsAsync(name)).ShouldBeEmpty();

    // ------------------------------------------------------------ diagnosis

    [When(@"^I ask why ""([^""]+)"" did not run$")]
    public async Task WhenIAskWhy(string name)
        => context.LastResult = await (await context.EnsureStartedAsync()).Scheduler.DiagnoseAsync(name);

    [When(@"^I ask why the waiting ""([^""]+)"" execution did not run$")]
    public async Task WhenIAskWhyTheExecution(string name)
    {
        var scheduler = (await context.EnsureStartedAsync()).Scheduler;
        var waiting = (await scheduler.GetExecutionsAsync(name)).Single(j => j.State is JobState.Scheduled or JobState.Enqueued);
        context.LastJobId = waiting.Id;
        context.LastResult = await scheduler.DiagnoseAsync(waiting.Id);
    }

    [Then(@"^the diagnosis finds (""[^""]+""(?:(?:, | and )""[^""]+"")*)$")]
    public void ThenTheDiagnosisFinds(string checks)
        => context.ResultAs<JobDiagnosis>().Findings.Select(f => f.Check.ToString()).ShouldBe(checks.Split('"').Where((_, i) => i % 2 == 1));

    [Then(@"^the diagnosis is about that execution and finds (""[^""]+""(?:(?:, | and )""[^""]+"")*)$")]
    public void ThenTheDiagnosisIsAboutThatExecution(string checks)
    {
        context.ResultAs<JobDiagnosis>().JobId.ShouldBe(context.LastJobId);
        ThenTheDiagnosisFinds(checks);
    }

    [Then(@"^the ""([^""]+)"" finding says ""(.+)""$")]
    public void ThenTheFindingSays(string check, string message)
        => context.ResultAs<JobDiagnosis>().Findings.Single(f => f.Check.ToString() == check).Message.ShouldBe(message);

    [Given(@"^""([^""]+)"" runs only on nodes with the role ""([^""]+)""$")]
    public void GivenRunsOnlyOnNodesWithTheRole(string name, string role) => context.RegisterJob(name, job => job.RequireRole(role));
}
