using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cronlyn.Engine;
using Cronlyn.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Cronlyn.Specs.Steps.Core;

/// <summary>Scenario state of the recurring-job, schedule-kind and calendar steps.</summary>
public sealed class RecurringState
{
    public Page<RecurringJob>? Page { get; set; }
    public string? QueriedJobName { get; set; }
    public int QueryLimit { get; set; }
    public Dictionary<string, string?> Configuration { get; } = [];
    /// <summary>The occurrence keys the enqueue filter of <see cref="OccurrenceRecorder"/> saw, on every node.</summary>
    public ConcurrentQueue<string?> OccurrencesBuilt { get; } = new();
    public bool RecorderAdded { get; set; }

    /// <summary>The occurrence key at which the first node whose filter sees it crashes (<see cref="CrashedNode"/>).</summary>
    public string? CrashOn { get; set; }

    private string? _crashedNode;

    public string? CrashedNode => Volatile.Read(ref _crashedNode);

    /// <summary>True on the node that crashes: the first one to see <see cref="CrashOn"/>.</summary>
    public bool Crashes(string node) => (Interlocked.CompareExchange(ref _crashedNode, node, null) ?? node) == node;
    public TestHolidayProvider? Holidays { get; set; }
}

/// <summary>
/// An enqueue filter that records each recurring occurrence it sees, and stops the node told to crash between the claim and the insert by
/// throwing <see cref="OperationCanceledException"/> (any other exception would veto the occurrence, which stores it as skipped).
/// </summary>
public sealed class OccurrenceRecorder(RecurringState state, TestNodeInfo node) : IEnqueueFilter
{
    public Task OnEnqueueAsync(EnqueueContext context, CancellationToken cancellationToken)
    {
        if (context.RecurringJobName is not { } name)
        {
            return Task.CompletedTask;
        }

        var key = ScheduleMath.OccurrenceKey(name, context.DueAt);
        state.OccurrencesBuilt.Enqueue(key);
        return key == state.CrashOn && state.Crashes(node.Name)
            ? throw new OperationCanceledException($"Simulated crash of {node.Name} between the claim and the insert.")
            : Task.CompletedTask;
    }
}

/// <summary>CORE: RecurringJobs.feature and ScheduleKinds.feature (runtime recurring jobs, declarations, configuration, intervals, ends).</summary>
[Binding]
public sealed class RecurringJobSteps(CronlynTestContext context, RecurringState state, CoreState core)
{
    // ------------------------------------------------------------ registration and declarations

    [Given(@"^""([^""]+)"" is registered$")]
    [Given(@"^""([^""]+)"" is registered without a schedule$")]
    [Given(@"^only ""([^""]+)"" is registered$")]
    public void GivenIsRegistered(string name) => context.RegisterJob(name);

    [Given(@"^""([^""]+)"" and ""([^""]+)"" are registered$")]
    public void GivenAreRegistered(string first, string second)
    {
        context.RegisterJob(first);
        context.RegisterJob(second);
    }

    [Given(@"^""([^""]+)"" runs with cron ""([^""]+)"" and the payload (\{.*\})$")]
    public void GivenRunsWithCronAndPayload(string name, string cron, string payload)
        => context.RegisterJob(name, job => job.RunOn(cron, null, JsonNode.Parse(payload)!.AsObject()));

    [Given(@"^""([^""]+)"" also runs as ""([^""]+)"" with cron ""([^""]+)""((?: and the payload \{.*\})?)$")]
    public void GivenAlsoRunsAs(string name, string recurringJobName, string cron, string payloadPart)
        => context.RegisterJob(name, job => job.RunOn(new RecurringSchedule { Cron = cron }, recurringJobName, PayloadObject(payloadPart)));

    [Given(@"^""([^""]+)"" runs with cron ""([^""]+)"" until (\S+)$")]
    public void GivenRunsUntil(string name, string cron, string end)
        => context.RegisterJob(name, job => job.RunOn(new RecurringSchedule { Cron = cron, EndAt = CronlynTestContext.ParseTime(end) }));

    [Given(@"^""([^""]+)"" runs with cron ""([^""]+)"" at most (\d+) times((?:, skipping on ""[^""]+"")?)$")]
    public void GivenRunsAtMost(string name, string cron, int times, string skipPart)
        => context.RegisterJob(name, job => job.RunOn(new RecurringSchedule { Cron = cron, MaxOccurrences = times, SkipOn = Quoted(skipPart) }));

    [Given(@"^""([^""]+)"" runs every ""([^""]+)"" after the previous run ends((?:, until \S+)?)$")]
    public void GivenRunsAfterCompletion(string name, string interval, string endPart)
        => context.RegisterJob(name, job => job.RunOn(new RecurringSchedule
        {
            Interval = ParseSpan(interval),
            AfterCompletion = true,
            EndAt = endPart.Length == 0 ? null : CronlynTestContext.ParseTime(endPart.Split(' ')[^1]),
        }));

    [When(@"^I register ""([^""]+)"" with the interval ""([^""]+)""((?: starting at \S+)?)((?: in time zone ""[^""]+"")?)$")]
    public Task WhenIRegisterWithTheInterval(string name, string interval, string startPart, string timeZonePart)
    {
        var schedule = new RecurringSchedule
        {
            Interval = ParseSpan(interval),
            StartAt = startPart.Length == 0 ? null : CronlynTestContext.ParseTime(startPart.Split(' ')[^1]),
            TimeZone = Quoted(timeZonePart),
        };
        context.RegisterJob(name, job => job.RunOn(schedule));
        return context.EnsureStartedAsync();
    }

    [When(@"^I register ""([^""]+)"" with cron ""([^""]+)"" starting at (\S+)$")]
    public Task WhenIRegisterStartingAt(string name, string cron, string start)
    {
        context.RegisterJob(name, job => job.RunOn(new RecurringSchedule { Cron = cron, StartAt = CronlynTestContext.ParseTime(start) }));
        return context.EnsureStartedAsync();
    }

    [Then(@"^the recurring job ""([^""]+)"" exists for the job ""([^""]+)"" with the source ""([^""]+)""$")]
    public async Task ThenTheRecurringJobExists(string name, string jobName, string source)
    {
        var job = await GetAsync(name);
        (job.JobName, job.Source).ShouldBe((jobName, Enum.Parse<RecurringJobSource>(source)));
    }

    [Then(@"^""([^""]+)"" has run (\d+) times, once with the payload (\{.*?\}) at (\S+) and once with the payload (\{.*?\}) at (\S+)$")]
    public async Task ThenHasRunWithPayloadsAt(string name, int times, string firstPayload, string firstAt, string secondPayload, string secondAt)
    {
        await context.WaitUntilIdleAsync();
        var runs = context.Runs.Of(name).OrderBy(r => r.StartedAt).ToList();
        runs.Count.ShouldBe(times);
        runs[0].StartedAt.ShouldBe(CronlynTestContext.ParseTime(firstAt));
        JsonNode.DeepEquals(runs[0].Payload, JsonNode.Parse(firstPayload)).ShouldBeTrue($"First payload: {runs[0].Payload?.ToJsonString()}");
        runs[1].StartedAt.ShouldBe(CronlynTestContext.ParseTime(secondAt));
        JsonNode.DeepEquals(runs[1].Payload, JsonNode.Parse(secondPayload)).ShouldBeTrue($"Second payload: {runs[1].Payload?.ToJsonString()}");
    }

    [Then(@"^the start fails with a message naming the recurring job ""([^""]+)""$")]
    public void ThenTheStartFailsNamingTheRecurringJob(string name)
        => context.ResultAs<CronlynException>().Message.ShouldContain($"recurring job '{name}'");

    [Then(@"^the start fails with a message naming ""([^""]+)""$")]
    public void ThenTheStartFailsNaming(string text) => context.ResultAs<CronlynException>().Message.ShouldContain(text);

    // ------------------------------------------------------------ runtime recurring jobs

    /// <summary>Added through <see cref="IJobScheduler.AddOrUpdateRecurringAsync(string, string, RecurringSchedule, JsonElement?, CancellationToken)"/> once the nodes start.</summary>
    [Given(@"^the recurring job ""([^""]+)"" runs ""([^""]+)"" with cron ""([^""]+)""((?: in time zone ""[^""]+"")?)((?: and the payload \{.*\})?)$")]
    public void GivenTheRecurringJobRuns(string name, string jobName, string cron, string timeZonePart, string payloadPart)
    {
        context.EnsureJobRegistered(jobName);
        var schedule = new RecurringSchedule { Cron = cron, TimeZone = Quoted(timeZonePart) };
        context.AfterStart.Add(async () =>
            (await context.Scheduler.AddOrUpdateRecurringAsync(name, jobName, schedule, PayloadElement(payloadPart))).ShouldBe(RecurringJobChange.Created));
    }

    [Given(@"^the recurring job ""([^""]+)"" runs ""([^""]+)"" with the schedule (\{.*\})$")]
    public void GivenTheRecurringJobRunsWithTheSchedule(string name, string jobName, string json)
    {
        context.EnsureJobRegistered(jobName);
        var schedule = ScheduleMath.FromJson(json);
        context.AfterStart.Add(async () => (await context.Scheduler.AddOrUpdateRecurringAsync(name, jobName, schedule)).ShouldBe(RecurringJobChange.Created));
    }

    [Given(@"^(\d+) recurring jobs of ""([^""]+)"" run with cron ""([^""]+)"", skipping on ""([^""]+)""$")]
    public void GivenRecurringJobsOf(int count, string jobName, string cron, string calendar)
    {
        context.EnsureJobRegistered(jobName);
        var schedule = new RecurringSchedule { Cron = cron, SkipOn = calendar };
        context.AfterStart.Add(async () =>
        {
            for (var i = 1; i <= count; i++)
            {
                await context.Scheduler.AddOrUpdateRecurringAsync(string.Create(CultureInfo.InvariantCulture, $"{jobName}-{i}"), jobName, schedule);
            }
        });
    }

    [When(@"^I add or update the recurring job ""([^""]+)"" for ""([^""]+)"" with cron ""([^""]+)""((?: in time zone ""[^""]+"")?)((?: and the payload \{.*\})?)$")]
    public Task WhenIAddOrUpdate(string name, string jobName, string cron, string timeZonePart, string payloadPart)
        => AddOrUpdateAsync(name, jobName, new RecurringSchedule { Cron = cron, TimeZone = Quoted(timeZonePart) }, PayloadElement(payloadPart));

    [When(@"^I add or update the recurring job ""([^""]+)"" for ""([^""]+)"" with the schedule (\{.*\})$")]
    public Task WhenIAddOrUpdateWithTheSchedule(string name, string jobName, string json)
        => AddOrUpdateAsync(name, jobName, ScheduleMath.FromJson(json), null);

    [When(@"^I change the end date of ""([^""]+)"" to (\S+)$")]
    public async Task WhenIChangeTheEndDate(string name, string end)
    {
        var current = await GetAsync(name);
        await context.Scheduler.AddOrUpdateRecurringAsync(
            name, current.JobName, current.Schedule with { EndAt = CronlynTestContext.ParseTime(end) }, PayloadElement(current.Payload));
        await context.WaitUntilIdleAsync();
    }

    [Then(@"^the error message names ""([^""]+)""$")]
    public void ThenTheErrorMessageNames(string field) => context.ResultAs<CronlynException>().Message.ShouldContain(field, Case.Sensitive);

    [Then(@"^the result is ""([^""]+)""$")]
    public void ThenTheResultIs(string change) => context.ResultAs<RecurringJobChange>().ShouldBe(Enum.Parse<RecurringJobChange>(change));

    [Then(@"^the recurring job ""([^""]+)"" was last updated at (\S+)$")]
    public async Task ThenLastUpdatedAt(string name, string at) => (await GetAsync(name)).UpdatedAt.ShouldBe(CronlynTestContext.ParseTime(at));

    [Then(@"^the recurring job ""([^""]+)"" has the cron ""([^""]+)"" in time zone ""([^""]+)""((?: and the payload \{.*\})?)$")]
    public async Task ThenHasTheCron(string name, string cron, string timeZone, string payloadPart)
    {
        var job = await GetAsync(name);
        (job.Schedule.Cron, job.Schedule.TimeZone ?? "UTC").ShouldBe((cron, timeZone));
        if (payloadPart.Length > 0)
        {
            JsonNode.DeepEquals(JsonNode.Parse(job.Payload!), JsonNode.Parse(PayloadText(payloadPart))).ShouldBeTrue($"Payload: {job.Payload}");
        }
    }

    [Given(@"^the recurring job ""([^""]+)"" is paused with the reason ""([^""]+)""$")]
    public void GivenPausedWithTheReason(string name, string reason)
        => context.AfterStart.Add(async () =>
        {
            // Written on the row as PauseRecurringAsync writes it, by "code" (the actor of a call from code), so OpsSteps' Then step reads it back.
            var row = (await context.JobStorage.GetRecurringJobAsync(name)).ShouldNotBeNull();
            var paused = row with { IsPaused = true, PauseReason = reason, PausedBy = "code", PausedAt = context.Clock.GetUtcNow() };
            (await context.JobStorage.SaveRecurringJobAsync(
                new RecurringJobWrite { Job = paused, ExpectedRevision = row.Revision, ExpectedLastOccurrence = row.LastOccurrence })).ShouldBeTrue();
        });

    [Then(@"^the recurring job ""([^""]+)"" still runs ""([^""]+)""$")]
    public async Task ThenStillRuns(string name, string jobName) => (await GetAsync(name)).JobName.ShouldBe(jobName);

    [Then(@"^no recurring job is stored for ""([^""]+)""$")]
    public async Task ThenNoRecurringJobIsStored(string jobName)
        => (await (await context.EnsureStartedAsync()).Scheduler.QueryRecurringJobsAsync(jobName)).Items.ShouldBeEmpty();

    [When(@"^I query the recurring jobs of ""([^""]+)"" with a limit of (\d+)$")]
    public async Task WhenIQueryTheRecurringJobs(string jobName, int limit)
    {
        (state.QueriedJobName, state.QueryLimit) = (jobName, limit);
        state.Page = await (await context.EnsureStartedAsync()).Scheduler.QueryRecurringJobsAsync(jobName, null, limit);
    }

    [When(@"^I query the next page$")]
    public async Task WhenIQueryTheNextPage()
        => state.Page = await context.Scheduler.QueryRecurringJobsAsync(state.QueriedJobName, state.Page.ShouldNotBeNull().NextCursor.ShouldNotBeNull(), state.QueryLimit);

    [Then(@"^the page lists ""([^""]+)"" and has (a|no) next cursor$")]
    public void ThenThePageLists(string name, string cursor)
    {
        var page = state.Page.ShouldNotBeNull();
        page.Items.ShouldHaveSingleItem().Name.ShouldBe(name);
        (page.NextCursor is not null).ShouldBe(cursor == "a");
    }

    [When(@"^I remove the recurring job ""([^""]+)""$")]
    public async Task WhenIRemove(string name)
    {
        context.LastResult = await CatchAsync(async () => await (await context.EnsureStartedAsync()).Scheduler.RemoveRecurringAsync(name));
        await context.WaitUntilIdleAsync();
    }

    [Then(@"^the removal returns (true|false)$")]
    public void ThenTheRemovalReturns(string result) => context.ResultAs<bool>().ShouldBe(result == "true");

    [When(@"^I pause the recurring job ""([^""]+)""$")]
    public async Task WhenIPauseTheRecurringJob(string name)
        => context.LastResult = await CatchAsync(async () =>
        {
            await (await context.EnsureStartedAsync()).Scheduler.PauseRecurringAsync(name);
            return true;
        });

    [Then(@"^the recurring job ""([^""]+)"" still exists$")]
    public async Task ThenStillExists(string name) => await GetAsync(name);

    [Then(@"^the recurring jobs ""([^""]+)"" and ""([^""]+)"" still exist$")]
    public async Task ThenBothStillExist(string first, string second)
    {
        await GetAsync(first);
        await GetAsync(second);
    }

    [Then(@"^the audit log records ""([^""]+)"" for ""([^""]+)""((?: by ""[^""]+"")?)$")]
    public async Task ThenTheAuditLogRecords(string action, string target, string actorPart)
    {
        await context.EnsureStartedAsync();
        var entry = (await context.JobStorage.QueryAuditAsync(new AuditQuery { Target = target })).Items.Where(e => e.Action == action).ShouldHaveSingleItem();
        entry.Succeeded.ShouldBeTrue();
        if (Quoted(actorPart) is { } actor)
        {
            entry.Actor.ShouldBe(actor);
        }
    }

    [Then(@"^the audit log has no entry for ""([^""]+)"" after its creation$")]
    public async Task ThenTheAuditLogHasNoEntryAfterCreation(string target)
        => (await context.JobStorage.QueryAuditAsync(new AuditQuery { Target = target })).Items.ShouldHaveSingleItem().Action.ShouldBe("schedule-recurring");

    [Then(@"^""([^""]+)"" has run (\d+) times?, with the payload (\{.*\})$")]
    public async Task ThenHasRunWithThePayload(string name, int times, string payload)
    {
        await context.WaitUntilIdleAsync();
        var runs = context.Runs.Of(name);
        runs.Count.ShouldBe(times);
        var expected = JsonNode.Parse(payload);
        runs.All(r => JsonNode.DeepEquals(r.Payload, expected)).ShouldBeTrue(string.Join(", ", runs.Select(r => r.Payload?.ToJsonString())));
    }

    [Then(@"^the preview lists (.+)$")]
    public void ThenThePreviewLists(string list)
    {
        var expected = ParseList(list);
        var actual = context.ResultAs<IReadOnlyList<DateTimeOffset>>();
        actual.ShouldBe(expected);
        actual.Select(a => a.Offset).ShouldBe(expected.Select(e => e.Offset));
    }

    [When(@"^I preview the schedule with cron ""([^""]+)""((?: in time zone ""[^""]+"")?) for the recurring job ""([^""]+)"" of ""([^""]+)""$")]
    public async Task WhenIPreview(string cron, string timeZonePart, string name, string jobName)
        => context.LastResult = await (await context.EnsureStartedAsync()).Scheduler.GetNextOccurrencesAsync(
            name, jobName, new RecurringSchedule { Cron = cron, TimeZone = Quoted(timeZonePart) });

    // ------------------------------------------------------------ stored rows, startup and upgrades

    [Given(@"^0\.1 stored the recurring job ""([^""]+)"" with cron ""([^""]+)"", changed at runtime from the declared cron ""([^""]+)""$")]
    public Task GivenStoredBy01(string name, string cron, string declared)
        => context.SharedInMemoryStorage.StoreRecurringJobAsync(
            name, name, new RecurringSchedule { Cron = cron }, RecurringJobSource.Code, context.Clock.GetUtcNow(), ScheduleMath.LegacyFingerprint(declared, null));

    [Given(@"^""([^""]+)"" is stored as a recurring job declared in (code|configuration)$")]
    public Task GivenStoredAsDeclared(string name, string source)
        => context.SharedInMemoryStorage.StoreRecurringJobAsync(
            name, name, new RecurringSchedule { Cron = "0 2 * * *" }, source == "code" ? RecurringJobSource.Code : RecurringJobSource.Configuration, context.Clock.GetUtcNow());

    [Given(@"^the recurring job ""([^""]+)"" is stored for ""([^""]+)"" with the source ""([^""]+)""$")]
    public Task GivenStoredWithTheSource(string name, string jobName, string source)
        => context.SharedInMemoryStorage.StoreRecurringJobAsync(
            name, jobName, new RecurringSchedule { Cron = "0 6 * * *" }, Enum.Parse<RecurringJobSource>(source), context.Clock.GetUtcNow());

    /// <summary>Stored as a runtime row, without the calendar check of AddOrUpdateRecurringAsync (the calendar was deleted since). Captures the logs.</summary>
    [Given(@"^the recurring job ""([^""]+)"" is stored for ""([^""]+)"" with cron ""([^""]+)"", skipping on ""([^""]+)""$")]
    public Task GivenStoredSkippingOn(string name, string jobName, string cron, string calendar)
    {
        context.ServiceConfiguration.Add(services => services.AddSingleton<ILoggerProvider>(core.Logs));
        return context.SharedInMemoryStorage.StoreRecurringJobAsync(
            name, jobName, new RecurringSchedule { Cron = cron, SkipOn = calendar }, RecurringJobSource.Runtime, context.Clock.GetUtcNow());
    }

    [Given(@"^the node is named ""([^""]+)""$")]
    public void GivenTheNodeIsNamed(string name) => context.NodeConfiguration.Add((_, cronlyn) => cronlyn.Node.Name = name);

    [Given(@"^the configuration section ""([^""]+)"" holds:$")]
    public void GivenTheConfigurationSectionHolds(string section, DataTable table)
    {
        foreach (var row in table.Rows)
        {
            state.Configuration[$"{section}:{row["key"]}"] = row["value"];
        }
    }

    [Given(@"^the configuration has no section ""([^""]+)""$")]
    public void GivenTheConfigurationHasNoSection(string section)
        => state.Configuration.Keys.ShouldNotContain(k => k.StartsWith(section + ":", StringComparison.Ordinal));

    [Given(@"^Cronlyn reads its recurring jobs from ""([^""]+)""$")]
    public void GivenCronlynReadsFrom(string section)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(state.Configuration).Build();
        context.CronlynConfiguration.Add(cronlyn => cronlyn.AddRecurringJobs(configuration.GetSection(section)));
    }

    [Given(@"^Cronlyn does not read recurring jobs from configuration$")]
    public void GivenCronlynDoesNotRead() => state.Configuration.ShouldBeEmpty();

    // ------------------------------------------------------------ several nodes

    /// <summary>A real enqueue filter on every node (<c>cronlyn.AddEnqueueFilter</c>): counts the occurrences it sees across the nodes.</summary>
    [Given(@"^an enqueue filter records every job it sees$")]
    public void GivenAnEnqueueFilter() => AddOccurrenceRecorder();

    [Then(@"^the enqueue filter saw the (\d\d:\d\d) occurrence of ""([^""]+)"" (\d+) times?$")]
    public void ThenTheEnqueueFilterSaw(string time, string name, int times)
        => state.OccurrencesBuilt.Count(k => k == ScheduleMath.OccurrenceKey(name, Today(time))).ShouldBe(times);

    /// <summary>
    /// The first node whose enqueue filter sees the occurrence (it won the claim) dies before inserting it: the filter throws an
    /// <see cref="OperationCanceledException"/> there, which a filter's veto lets through, then the node is disposed and removed from the
    /// scenario. Drives the clock to the occurrence, so the next clock move starts after the crash.
    /// </summary>
    [Given(@"^the node that claims the (\d\d:\d\d) occurrence of ""([^""]+)"" crashes before storing it$")]
    public async Task GivenTheClaimingNodeCrashes(string time, string name)
    {
        var occurrence = Today(time);
        state.CrashOn = ScheduleMath.OccurrenceKey(name, occurrence);
        AddOccurrenceRecorder();
        try
        {
            await context.AdvanceToAsync(occurrence);
        }
        catch (OperationCanceledException) when (state.CrashedNode is not null)
        {
            // The crash surfaced in this step's wait for the node, rather than in the node's own loop.
        }

        var dead = context.Nodes.Single(n => n.Name == state.CrashedNode.ShouldNotBeNull("No node claimed the occurrence."));
        context.Nodes.Remove(dead);
        await dead.DisposeAsync();
        (await context.FindLatestJobAsync(context.RegisteredJobNames.Single())).ShouldBeNull();
    }

    private void AddOccurrenceRecorder()
    {
        if (!state.RecorderAdded)
        {
            state.RecorderAdded = true;
            context.CronlynConfiguration.Add(cronlyn =>
            {
                cronlyn.Services.AddSingleton(state);
                cronlyn.AddEnqueueFilter<OccurrenceRecorder>();
            });
        }
    }

    [Then(@"^exactly one execution is created for the (\d\d:\d\d) occurrence of ""([^""]+)""((?:, at \S+)?)$")]
    public async Task ThenExactlyOneExecutionForTheOccurrence(string time, string name, string atPart)
    {
        await context.WaitUntilIdleAsync();
        var key = ScheduleMath.OccurrenceKey(name, Today(time));
        var page = await context.JobStorage.QueryJobsAsync(new JobQuery { RecurringJobName = name, Limit = 100 });
        var job = page.Items.Where(j => j.OccurrenceKey == key).ShouldHaveSingleItem();
        if (atPart.Length > 0)
        {
            job.CreatedAt.ShouldBe(CronlynTestContext.ParseTime(atPart.Split(' ')[^1]));
        }
    }

    // ------------------------------------------------------------ runs that take time, overlap

    /// <summary>Each run blocks on the fake clock; its end is a stop of <see cref="CronlynTestContext.AdvanceToAsync"/>, so the next run sees it end on time.</summary>
    [Given(@"^each run of ""([^""]+)"" needs (\d+) minutes$")]
    public void GivenEachRunNeeds(string name, int minutes)
    {
        var duration = TimeSpan.FromMinutes(minutes);
        context.Runs.SetBehaviour(name, run =>
        {
            context.WakeUps.Add(run.StartedAt + duration);
            return run.BlockOn(Task.Delay(duration, context.Clock));
        });
    }

    [Then(@"^the (\d\d:\d\d) occurrences of ""([^""]+)"" and ""([^""]+)"" are recorded as ""([^""]+)""$")]
    public async Task ThenTheOccurrencesAreRecordedAs(string time, string first, string second, string expected)
    {
        await ThenTheOccurrenceOfIsRecordedAs(time, first, expected);
        await ThenTheOccurrenceOfIsRecordedAs(time, second, expected);
    }

    [Then(@"^the (\d\d:\d\d) occurrence of ""([^""]+)"" is recorded as ""([^""]+)""$")]
    public async Task ThenTheOccurrenceOfIsRecordedAs(string time, string name, string expected)
        => (await OccurrenceAsync(name, Today(time))).State.ShouldBe(Enum.Parse<JobState>(expected));

    [Then(@"^""([^""]+)"" started (\d+) times, at (\d\d:\d\d), once for each customer$")]
    public void ThenStartedOnceForEachCustomer(string name, int times, string time)
    {
        var runs = context.Runs.Of(name);
        runs.Count.ShouldBe(times);
        runs.ShouldAllBe(r => r.StartedAt == Today(time));
        runs.Select(r => r.Payload!["customerId"]!.GetValue<int>()).Distinct().Count().ShouldBe(times);
    }

    [Then(@"^""([^""]+)"" started (\d+) times, at (\d\d:\d\d) and (\d\d:\d\d)$")]
    public void ThenStartedAt(string name, int times, string first, string second)
    {
        times.ShouldBe(2);
        context.Runs.Of(name).Select(r => r.StartedAt).Order().ShouldBe([Today(first), Today(second)]);
    }

    [Then(@"^""([^""]+)"" started at (\S+(?:, \S+)* and \S+)$")]
    public void ThenStartedAtEach(string name, string list)
        => context.Runs.Of(name).Select(r => r.StartedAt).Order().ShouldBe(ParseList(list));

    [Then(@"^""([^""]+)"" has run (\d+) times?, at (.+)$")]
    public async Task ThenHasRunAt(string name, int times, string list)
    {
        await context.WaitUntilIdleAsync();
        var expected = ParseList(list);
        expected.Count.ShouldBe(times);
        context.Runs.Of(name).Select(r => r.StartedAt).Order().ShouldBe(expected);
    }

    // ------------------------------------------------------------ schedule kinds

    [When(@"^the application is stopped until (\S+)$")]
    public async Task WhenTheApplicationIsStoppedUntil(string time)
    {
        await context.StopNodesAsync();
        context.SetCurrentTime(CronlynTestContext.ParseTime(time));
        await context.WaitUntilIdleAsync();
    }

    [Then(@"^the recurring job ""([^""]+)"" has ended, with no next occurrence$")]
    public async Task ThenHasEnded(string name)
    {
        await context.WaitUntilIdleAsync();
        (await GetAsync(name)).NextDueAt.ShouldBeNull();
        (await context.Scheduler.GetNextOccurrencesAsync(name, 1)).ShouldBeEmpty();
    }

    [Then(@"^the recurring job ""([^""]+)"" is due again at (\S+)$")]
    public async Task ThenIsDueAgainAt(string name, string at) => (await GetAsync(name)).NextDueAt.ShouldBe(CronlynTestContext.ParseTime(at));

    // ------------------------------------------------------------ helpers

    private async Task AddOrUpdateAsync(string name, string jobName, RecurringSchedule schedule, JsonElement? payload)
    {
        var scheduler = (await context.EnsureStartedAsync()).Scheduler;
        context.LastResult = await CatchAsync(async () => await scheduler.AddOrUpdateRecurringAsync(name, jobName, schedule, payload));
        await context.WaitUntilIdleAsync();
    }

    /// <summary>The value, or the <see cref="CronlynException"/> the call threw (read by "the call is refused with code ...").</summary>
    private static async Task<object> CatchAsync<T>(Func<Task<T>> call)
    {
        try
        {
            return (await call())!;
        }
        catch (CronlynException exception)
        {
            return exception;
        }
    }

    private async Task<RecurringJob> GetAsync(string name)
        => (await (await context.EnsureStartedAsync()).Scheduler.GetRecurringJobAsync(name)).ShouldNotBeNull($"The recurring job '{name}' does not exist.");

    private async Task<JobExecution> OccurrenceAsync(string name, DateTimeOffset occurrence)
    {
        await context.WaitUntilIdleAsync();
        var key = ScheduleMath.OccurrenceKey(name, occurrence);
        var page = await context.JobStorage.QueryJobsAsync(new JobQuery { RecurringJobName = name, Limit = 1000 });
        return page.Items.Where(j => j.OccurrenceKey == key).ShouldHaveSingleItem();
    }

    private DateTimeOffset Today(string time)
    {
        var day = DateOnly.FromDateTime(context.Clock.GetUtcNow().UtcDateTime);
        return new DateTimeOffset(day.ToDateTime(TimeOnly.Parse(time, CultureInfo.InvariantCulture)), TimeSpan.Zero);
    }

    internal static List<DateTimeOffset> ParseList(string list)
        => [.. list.Replace(" and ", ", ", StringComparison.Ordinal).Split(", ").Select(CronlynTestContext.ParseTime)];

    internal static TimeSpan ParseSpan(string text) => TimeSpan.Parse(text, CultureInfo.InvariantCulture);

    /// <summary>The first quoted value of an optional part (<c> in time zone "X"</c>), or null when the part is empty.</summary>
    internal static string? Quoted(string part) => part.Length == 0 ? null : part.Split('"')[1];

    private static string PayloadText(string part) => part[part.IndexOf('{', StringComparison.Ordinal)..];

    private static JsonObject? PayloadObject(string part) => part.Length == 0 ? null : JsonNode.Parse(PayloadText(part))!.AsObject();

    private static JsonElement? PayloadElement(string? part)
    {
        if (string.IsNullOrEmpty(part))
        {
            return null;
        }

        using var document = JsonDocument.Parse(part[0] == '{' ? part : PayloadText(part));
        return document.RootElement.Clone();
    }
}
