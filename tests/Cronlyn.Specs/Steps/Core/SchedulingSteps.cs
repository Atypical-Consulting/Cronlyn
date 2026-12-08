using System.Globalization;
using System.Text.Json.Nodes;

namespace Cronlyn.Specs.Steps.Core;

/// <summary>CORE: Scheduling.feature.</summary>
[Binding]
public sealed class SchedulingSteps(CronlynTestContext context, CoreState state)
{
    [When(@"^I enqueue ""([^""]+)"" with payload (\{.*\})$")]
    public async Task WhenIEnqueueWithPayload(string name, string json)
    {
        context.LastResult = await context.EnqueueAsync(name, JsonNode.Parse(json)!.AsObject());
        await context.WaitUntilIdleAsync();
    }

    [Then(@"^the enqueue call returns a job id$")]
    public async Task ThenTheEnqueueCallReturnsAJobId()
    {
        var id = context.ResultAs<JobId>();
        id.Value.ShouldNotBe(Guid.Empty);
        (await context.Scheduler.GetJobAsync(id)).ShouldNotBeNull();
    }

    [When(@"^I schedule ""([^""]+)"" to run in (\d+) (second|minute|hour|day)s?$")]
    public async Task WhenISchedule(string name, int amount, string unit)
    {
        context.EnsureJobRegistered(name);
        await context.EnsureStartedAsync();
        var runAt = context.Clock.GetUtcNow() + CronlynTestContext.ParseDuration(amount, unit);
        context.LastJobId = await context.Scheduler.ScheduleAsync(name, null, runAt);
        await context.WaitUntilIdleAsync();
    }

    [When(@"^I register ""([^""]+)"" with cron ""([^""]+)""((?: in time zone ""[^""]+"")?)$")]
    public Task WhenIRegister(string name, string cron, string timeZonePart)
    {
        var timeZone = timeZonePart.Length == 0 ? null : timeZonePart.Split('"')[1];
        context.RegisterJob(name, job => job.RunOn(cron, timeZone));
        return context.EnsureStartedAsync();
    }

    [Then(@"^the next (\d+) occurrences of ""([^""]+)"" are (.+)$")]
    public async Task ThenTheNextOccurrencesAre(int count, string name, string list)
    {
        var expected = list.Replace(" and ", ", ", StringComparison.Ordinal).Split(", ").Select(Parse).ToList();
        var actual = await (await context.EnsureStartedAsync()).Scheduler.GetNextOccurrencesAsync(name, count);
        actual.ShouldBe(expected);
        actual.Select(a => a.Offset).ShouldBe(expected.Select(e => e.Offset)); // in the schedule's local time
    }

    [Then(@"^the next occurrence of ""([^""]+)"" is (\S+)$")]
    public async Task ThenTheNextOccurrenceIs(string name, string time)
    {
        await context.WaitUntilIdleAsync();
        var next = await context.Scheduler.GetNextOccurrencesAsync(name, 1);
        next.ShouldHaveSingleItem().ShouldBe(Parse(time));
    }

    [When(@"^clocks go (?:forward|back) on (\S+)$")]
    public async Task WhenClocksChange(string day)
    {
        state.Day = DateOnly.Parse(day, CultureInfo.InvariantCulture);
        context.IsStarted.ShouldBeFalse("The clock change is simulated from the day before, so the nodes must not have started.");
        var start = new DateTimeOffset(state.Day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).AddHours(-12);
        context.SetCurrentTime(start);
        await context.AdvanceToAsync(start.AddHours(36));
    }

    [Then(@"^""([^""]+)"" runs exactly once that day, at ((?:the first )?)(\d\d:\d\d) local time$")]
    public async Task ThenRunsExactlyOnceThatDay(string name, string first, string time)
    {
        var zone = await ZoneOfAsync(name);
        var run = RunsThatDay(name, zone).ShouldHaveSingleItem();
        var local = TimeZoneInfo.ConvertTime(run.StartedAt, zone);
        local.ToString("HH:mm", CultureInfo.InvariantCulture).ShouldBe(time);
        if (first.Length > 0)
        {
            zone.IsAmbiguousTime(local).ShouldBeTrue($"{local} is not in the repeated hour.");
            local.Offset.ShouldBe(zone.GetAmbiguousTimeOffsets(local).Max()); // the earlier instant has the summer offset
        }
    }

    [Then(@"^""([^""]+)"" runs (\d+) times during the repeated hour from (\d\d:\d\d) to (\d\d:\d\d) local time$")]
    public async Task ThenRunsDuringTheRepeatedHour(string name, int times, string from, string to)
    {
        var zone = await ZoneOfAsync(name);
        var (start, end) = (TimeOnly.Parse(from, CultureInfo.InvariantCulture), TimeOnly.Parse(to, CultureInfo.InvariantCulture));
        var runs = RunsThatDay(name, zone).Where(r => TimeOnly.FromDateTime(TimeZoneInfo.ConvertTime(r.StartedAt, zone).DateTime) is var t && t >= start && t < end);
        runs.Count().ShouldBe(times);
    }

    [Given(@"^the application was down from (\d\d:\d\d(?::\d\d)?) to (\d\d:\d\d(?::\d\d)?)$")]
    public void GivenTheApplicationWasDown(string from, string to)
    {
        state.DownFrom = TimeOnly.Parse(from, CultureInfo.InvariantCulture);
        state.DownTo = TimeOnly.Parse(to, CultureInfo.InvariantCulture);
    }

    [Given(@"^the misfire policy is ""([^""]+)""$")]
    public void GivenTheMisfirePolicyIs(string policy)
    {
        var misfire = Enum.Parse<MisfirePolicy>(policy);
        context.RegisterJob(context.RegisteredJobNames.Single(), job => job.Misfire = misfire);
    }

    /// <summary>
    /// With a downtime ("the application was down from ... to ..."): runs the node until the downtime starts, stops it, moves the clock to
    /// the end of the downtime and starts it again. Without one: stops every node and starts them again, at the same time, on the same storage.
    /// </summary>
    [When(@"^the application restarts$")]
    public async Task WhenTheApplicationRestarts()
    {
        if (state.DownFrom == default && state.DownTo == default)
        {
            await context.EnsureStartedAsync();
            await context.WaitUntilIdleAsync();
            await context.RestartAsync();
            await context.WaitUntilIdleAsync();
            return;
        }

        var day = DateOnly.FromDateTime(context.Clock.GetUtcNow().UtcDateTime);
        var downFrom = At(day, state.DownFrom);
        context.SetCurrentTime(downFrom.AddMinutes(-5));
        await context.AdvanceToAsync(downFrom);
        state.ExecutionsBefore = (await context.Scheduler.GetExecutionsAsync(context.RegisteredJobNames.Single())).Count;

        await context.StopNodesAsync();
        context.SetCurrentTime(At(day, state.DownTo));
        await context.WaitUntilIdleAsync();
    }

    [Then(@"^(\d+) catch-up executions are created$")]
    public async Task ThenCatchUpExecutionsAreCreated(int count)
    {
        var executions = await context.Scheduler.GetExecutionsAsync(context.RegisteredJobNames.Single());
        (executions.Count - state.ExecutionsBefore).ShouldBe(count);
    }

    [When(@"^I pause ""([^""]+)""$")]
    public async Task WhenIPause(string name)
    {
        await context.EnsureStartedAsync();
        await context.Scheduler.PauseRecurringAsync(name);
    }

    [When(@"^I resume ""([^""]+)""$")]
    public async Task WhenIResume(string name)
    {
        await context.EnsureStartedAsync();
        await context.Scheduler.ResumeRecurringAsync(name);
    }

    [When(@"^I trigger ""([^""]+)"" now$")]
    public async Task WhenITrigger(string name)
    {
        await context.EnsureStartedAsync();
        context.LastJobId = await context.Scheduler.TriggerRecurringAsync(name);
        await context.WaitUntilIdleAsync();
    }

    [When(@"^I update the cron of ""([^""]+)"" to ""([^""]+)""$")]
    public async Task WhenIUpdateTheCron(string name, string cron)
    {
        await context.EnsureStartedAsync();
        var current = (await context.Scheduler.GetRecurringJobAsync(name)).ShouldNotBeNull();
        using var payload = current.Payload is null ? null : System.Text.Json.JsonDocument.Parse(current.Payload);
        await context.Scheduler.AddOrUpdateRecurringAsync(name, current.JobName, current.Schedule with { Cron = cron }, payload?.RootElement);
        context.ExpectedAudit = ("update-schedule", name);
    }

    [Given(@"^""([^""]+)"" is stored as a recurring job$")]
    public Task GivenStoredAsARecurringJob(string name) => context.SharedInMemoryStorage.StoreRecurringJobAsync(name, "0 2 * * *", context.Clock.GetUtcNow());

    /// <summary>The job class is still registered, its <c>RunOn</c> deleted: since 0.2 a node removes only the code rows of the job types it registers.</summary>
    [Given(@"^no job class declares ""([^""]+)"" anymore$")]
    public void GivenNoJobClassDeclares(string name) => context.RegisterJob(name);

    [When(@"^the application starts$")]
    [When(@"^that application starts$")]
    public Task WhenTheApplicationStarts() => context.EnsureStartedAsync();

    [Given(@"^an application in client mode does not register ""([^""]+)""$")]
    public void GivenAClientModeApplication(string name)
    {
        context.ClientMode = true;
        context.RegisteredJobNames.ShouldNotContain(name);
    }

    [Then(@"^""([^""]+)"" is removed from the recurring jobs$")]
    public async Task ThenRemoved(string name) => (await context.JobStorage.GetRecurringJobAsync(name)).ShouldBeNull();

    [Then(@"^""([^""]+)"" is still stored as a recurring job$")]
    public async Task ThenStillStored(string name) => (await context.JobStorage.GetRecurringJobAsync(name)).ShouldNotBeNull();

    private IEnumerable<TestRun> RunsThatDay(string name, TimeZoneInfo zone)
        => context.Runs.Of(name).Where(r => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(r.StartedAt, zone).DateTime) == state.Day);

    private async Task<TimeZoneInfo> ZoneOfAsync(string name)
    {
        var recurring = await context.JobStorage.GetRecurringJobAsync(name) ?? throw new InvalidOperationException($"'{name}' is not a recurring job.");
        return recurring.Schedule.TimeZone is null ? TimeZoneInfo.Utc : TimeZoneInfo.FindSystemTimeZoneById(recurring.Schedule.TimeZone);
    }

    private static DateTimeOffset At(DateOnly day, TimeOnly time) => new(day.ToDateTime(time), TimeSpan.Zero);

    private static DateTimeOffset Parse(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    [Then(@"^(\d+) executions? (?:is|are) created for the \d\d:\d\d occurrence$")]
    public async Task ThenExecutionsAreCreatedForTheOccurrence(int count)
    {
        var executions = await context.Scheduler.GetExecutionsAsync(context.RegisteredJobNames.Single());
        (executions.Count - state.ExecutionsBefore).ShouldBe(count);
    }

    [Then(@"^executions are created for the (.+) occurrences only$")]
    public async Task ThenExecutionsAreCreatedForTheOccurrencesOnly(string occurrences)
    {
        var day = DateOnly.FromDateTime(context.Clock.GetUtcNow().UtcDateTime);
        var expected = occurrences.Split([", ", " and "], StringSplitOptions.None)
            .Select(time => At(day, TimeOnly.Parse(time, CultureInfo.InvariantCulture)))
            .ToHashSet();
        var executions = await context.Scheduler.GetExecutionsAsync(context.RegisteredJobNames.Single());
        var downFrom = At(day, state.DownFrom);
        var created = executions
            .Select(e => Parse(e.OccurrenceKey!.Split('@')[1]))
            .Where(o => o > downFrom)
            .ToHashSet();

        created.ShouldBe(expected, ignoreOrder: true);
        (executions.Count - state.ExecutionsBefore).ShouldBe(expected.Count);
    }
}
