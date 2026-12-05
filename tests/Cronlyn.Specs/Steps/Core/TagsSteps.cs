using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Cronlyn.Specs.Steps.Shared;
using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Specs.Steps.Core;

/// <summary>CORE: TagsAndRunReports.feature, job tags and run reports. Tag steps are shared with MCPServer.feature and LifecycleHooks.feature.</summary>
[Binding]
public sealed partial class TagsSteps(CronlynTestContext context, LifecycleProbe probe, CoreState core, BulkRetryState bulk)
{
    /// <summary>One or more <c>"key" = "value"</c> pairs, separated by ", " or " and ".</summary>
    private const string Pairs = @"(""[^""]*"" = ""[^""]*""(?:(?:, | and )""[^""]*"" = ""[^""]*"")*)";

    private readonly Dictionary<(string Key, string Value), List<JobId>> _byTag = [];
    private IReadOnlyList<JobExecution> _found = [];
    private (string Key, string Value) _tag;
    private string _text = "";

    // ------------------------------------------------------------ setting tags

    [When(@"^""([^""]+)"" is enqueued with the tags? " + Pairs + "$")]
    public Task WhenEnqueuedWithTags(string name, string pairs) => EnqueueTaggedAsync(name, ParsePairs(pairs));

    [When(@"^""([^""]+)"" is enqueued with a tag whose key has (\d+) characters and whose value has (\d+) characters$")]
    public Task WhenEnqueuedWithATagAtTheLimits(string name, int keyLength, int valueLength)
    {
        _tag = (new string('k', keyLength), new string('v', valueLength));
        return EnqueueTaggedAsync(name, new Dictionary<string, string> { [_tag.Key] = _tag.Value });
    }

    [When(@"^""([^""]+)"" is enqueued with (\d+) tags$")]
    public Task WhenEnqueuedWithTags(string name, int count)
        => EnqueueTaggedAsync(name, Enumerable.Range(1, count).ToDictionary(i => $"tag{i}", i => "v", StringComparer.Ordinal));

    /// <summary>The most recent job of the scenario (for example the one an MCP agent just scheduled).</summary>
    [Then(@"^the stored job carries the tags? " + Pairs + "$")]
    public async Task ThenTheStoredJobCarries(string pairs) => ShouldCarry(await LatestJobAsync(context), ParsePairs(pairs));

    [Then(@"^the stored job carries that tag$")]
    public async Task ThenTheStoredJobCarriesThatTag()
        => (await LatestJobAsync(context)).Tags.ShouldContainKeyAndValue(_tag.Key, _tag.Value);

    [Then(@"^the call throws a CronlynException with code ""([^""]+)"" whose message names the tag ""([^""]*)""$")]
    public void ThenTheCallThrowsNamingTheTag(string code, string key)
        => ShouldBeRefused(code).Message.ShouldContain($"'{key}'");

    [Then(@"^the call throws a CronlynException with code ""([^""]+)"" whose message says a job holds at most (\d+) tags$")]
    public void ThenTheCallThrowsSayingAtMost(string code, int max)
        => ShouldBeRefused(code).Message.ShouldContain($"a job holds at most {max} tags");

    [Then(@"^no job of ""([^""]+)"" is stored$")]
    public async Task ThenNoJobIsStored(string name)
    {
        await context.EnsureStartedAsync();
        (await context.Scheduler.GetExecutionsAsync(name)).ShouldBeEmpty();
    }

    // ------------------------------------------------------------ finding jobs by tag

    /// <summary>
    /// The <c>job | tags</c> form of the shared "these jobs:" table (see <see cref="BulkSteps"/>): each row enqueued through
    /// <see cref="IJobScheduler.EnqueueAsync(string, System.Text.Json.JsonElement?, EnqueueOptions?, CancellationToken)"/> with its tags, written <c>k=v, k2=v2</c>.
    /// </summary>
    public static async Task StoreTaggedJobsAsync(CronlynTestContext context, DataTable table)
    {
        foreach (var name in table.Rows.Select(r => r["job"]).Distinct())
        {
            context.EnsureJobRegistered(name);
        }

        foreach (var row in table.Rows)
        {
            await context.EnqueueAsync(row["job"], options: new EnqueueOptions { Tags = ParseTagList(row["tags"]) });
        }

        await context.WaitUntilIdleAsync();
    }

    [When(@"^I query the jobs tagged " + Pairs + " through IJobScheduler$")]
    public async Task WhenIQueryTheJobsTagged(string pairs)
        => _found = (await context.Scheduler.QueryJobsAsync(new JobFilter { Tags = ParsePairs(pairs) }, limit: 500)).Items;

    [Then(@"^exactly (\d+) jobs? (?:is|are) returned: (.+)$")]
    public void ThenExactlyJobsAreReturned(int count, string description)
    {
        var names = JobNamePattern().Matches(description).Select(m => m.Groups[1].Value).Order(StringComparer.Ordinal);
        var tags = ParsePairs(description[description.IndexOf(" tagged ", StringComparison.Ordinal)..]);
        _found.Count.ShouldBe(count);
        _found.Select(j => j.JobName).Order(StringComparer.Ordinal).ShouldBe(names);
        _found.ShouldAllBe(j => tags.All(t => j.Tags.GetValueOrDefault(t.Key) == t.Value));
    }

    [Given(@"^(\d+) jobs of ""([^""]+)"" tagged ""([^""]+)"" = ""([^""]*)"" and (\d+) tagged ""([^""]+)"" = ""([^""]*)""$")]
    public async Task GivenTaggedJobs(int firstCount, string name, string firstKey, string firstValue, int secondCount, string secondKey, string secondValue)
    {
        foreach (var (count, key, value) in new[] { (firstCount, firstKey, firstValue), (secondCount, secondKey, secondValue) })
        {
            var ids = _byTag[(key, value)] = [];
            for (var i = 0; i < count; i++)
            {
                ids.Add(await context.EnqueueAsync(name, options: new EnqueueOptions { Tags = new Dictionary<string, string> { [key] = value } }));
            }
        }

        await context.WaitUntilIdleAsync();
    }

    [When(@"^I query the jobs tagged ""([^""]+)"" = ""([^""]*)"" through IJobScheduler, (\d+) per page, following the cursor to the last page$")]
    public async Task WhenIQueryPageByPage(string key, string value, int limit)
    {
        var seen = new List<JobExecution>();
        string? cursor = null;
        do
        {
            var page = await context.Scheduler.QueryJobsAsync(new JobFilter { Tags = new Dictionary<string, string> { [key] = value } }, cursor, limit);
            page.Items.Count.ShouldBeLessThanOrEqualTo(limit);
            seen.AddRange(page.Items);
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        _found = seen;
    }

    [Then(@"^I have seen the (\d+) jobs tagged ""([^""]+)"" = ""([^""]*)"" once each and none of the others$")]
    public void ThenIHaveSeenTheJobsOnceEach(int count, string key, string value)
    {
        _found.Count.ShouldBe(count);
        _found.Select(j => j.Id.ToString()).Order(StringComparer.Ordinal).ShouldBe(_byTag[(key, value)].Select(id => id.ToString()).Order(StringComparer.Ordinal));
    }

    // ------------------------------------------------------------ tag lifetime

    /// <summary>A chain has no enqueue options: an enqueue filter tags its first job, and only that one.</summary>
    [Given(@"^""([^""]+)"" was enqueued with the tag ""([^""]+)"" = ""([^""]*)"" in a chain followed by ""([^""]+)""$")]
    public async Task GivenATaggedChain(string parent, string key, string value, string child)
    {
        context.ServiceConfiguration.Add(s => s.AddSingleton(probe));
        probe.OnEnqueue = job =>
        {
            if (job.JobName == parent)
            {
                job.SetTag(key, value);
            }
        };
        context.CronlynConfiguration.Add(c => c
            .AddEnqueueFilter<TestEnqueueFilter>()
            .AddJob<ParentTestJob, JsonObject?, JsonObject?>(parent)
            .AddJob<ChildTestJob, JsonObject?>(child));
        await context.EnsureStartedAsync();
        context.LastJobId = await context.Scheduler.Chain()
            .Then<ParentTestJob>(new JsonObject { ["orderId"] = 981 })
            .Then<ChildTestJob>()
            .EnqueueAsync();
    }

    [Then(@"^the ""([^""]+)"" job carries the tags? " + Pairs + "$")]
    public async Task ThenTheJobCarries(string name, string pairs)
        => ShouldCarry((await context.FindLatestJobAsync(name)).ShouldNotBeNull($"'{name}' was not enqueued."), ParsePairs(pairs));

    [Given(@"^""([^""]+)"" was scheduled in (\d+) seconds with debounce key ""([^""]+)"" and the tags? " + Pairs + "$")]
    public async Task GivenScheduledWithDebounceAndTags(string name, int seconds, string key, string pairs)
        => core.FirstJobId = await ScheduleWithDebounceAsync(name, seconds, key, pairs);

    [When(@"^""([^""]+)"" is scheduled in (\d+) seconds with debounce key ""([^""]+)"" and the tags? " + Pairs + @", (\d+) seconds later$")]
    public async Task WhenScheduledAgainWithDebounceAndTags(string name, int seconds, string key, string pairs, int later)
    {
        context.SetCurrentTime(context.Clock.GetUtcNow().AddSeconds(later));
        context.LastResult = await ScheduleWithDebounceAsync(name, seconds, key, pairs);
    }

    [Then(@"^the waiting job carries the tags? " + Pairs + " and no other tag$")]
    public async Task ThenTheWaitingJobCarriesOnly(string pairs)
    {
        var job = (await context.Scheduler.GetJobAsync(core.FirstJobId)).ShouldNotBeNull();
        job.State.ShouldBe(JobState.Scheduled);
        job.Tags.OrderBy(t => t.Key, StringComparer.Ordinal).ShouldBe(ParsePairs(pairs).OrderBy(t => t.Key, StringComparer.Ordinal));
    }

    [When(@"^I retry the dead-lettered jobs tagged " + Pairs + " through IJobScheduler$")]
    public async Task WhenIRetryTheDeadLetteredJobsTagged(string pairs)
    {
        var tags = ParsePairs(pairs);
        bulk.TagFilter = tags;
        (await context.Scheduler.RetryManyAsync(new JobFilter { Tags = tags })).ShouldBe(bulk.Matching.Count);
    }

    [Then(@"^the job tagged ""([^""]+)"" = ""([^""]*)"" is left as it is$")]
    public async Task ThenTheJobTaggedIsLeft(string key, string value)
    {
        var id = bulk.TagsOf.Where(t => t.Value.GetValueOrDefault(key) == value).ShouldHaveSingleItem().Key;
        var job = (await context.JobStorage.GetJobAsync(id)).ShouldNotBeNull();
        (job.State, job.Attempt, job.RetryBudgetStart).ShouldBe((JobState.DeadLettered, 1, 0));
    }

    // ------------------------------------------------------------ run reports

    [Given(@"^""([^""]+)"" sets its run summary to ""([^""]*)""((?: and the metrics? ""[^""]+"" = [\d.]+(?: and ""[^""]+"" = [\d.]+)*)?)((?:, then throws an? \w+)?)$")]
    public void GivenSetsItsRunReport(string name, string summary, string metricsPart, string throwsPart)
    {
        var metrics = ParseMetrics(metricsPart);
        context.Runs.SetBehaviour(name, run =>
        {
            run.Context.Summary = summary;
            foreach (var (metric, value) in metrics)
            {
                run.Context.SetMetric(metric, value);
            }

            return throwsPart.EndsWith(nameof(HttpRequestException), StringComparison.Ordinal)
                ? Task.FromException(new HttpRequestException("Simulated failure."))
                : Task.CompletedTask;
        });
    }

    [Given(@"^""([^""]+)"" sets its run summary to a text of (\d+) characters$")]
    public void GivenSetsALongRunSummary(string name, int length)
    {
        _text = string.Concat(Enumerable.Range(0, length).Select(i => (char)('a' + (i % 26))));
        context.Runs.SetBehaviour(name, run =>
        {
            run.Context.Summary = _text;
            return Task.CompletedTask;
        });
    }

    [Then(@"^its attempt (\d+) ((?:is ""\w+"" and )?)carries the summary ""([^""]*)""((?: and the metrics? .+)?)$")]
    public async Task ThenItsAttemptCarries(int number, string outcomePart, string summary, string metricsPart)
    {
        var attempt = await AttemptAsync(number);
        if (outcomePart.Length > 0)
        {
            attempt.Outcome.ToString().ShouldBe(outcomePart.Split('"')[1]);
        }

        attempt.Summary.ShouldBe(summary);
        var metrics = ParseMetrics(metricsPart);
        attempt.Metrics.Count.ShouldBe(metrics.Count);
        foreach (var (metric, value) in metrics)
        {
            attempt.Metrics.ShouldContainKeyAndValue(metric, value);
        }
    }

    [Then(@"^its attempt (\d+) carries the first (\d+) characters of that text as its summary$")]
    public async Task ThenItsAttemptCarriesTheStartOfTheText(int number, int length)
        => (await AttemptAsync(number)).Summary.ShouldBe(_text[..length]);

    // ------------------------------------------------------------ helpers

    /// <summary>The most recent job in the storage.</summary>
    internal static async Task<JobExecution> LatestJobAsync(CronlynTestContext context)
    {
        await context.EnsureStartedAsync();
        return (await context.JobStorage.QueryJobsAsync(new JobQuery { Limit = 1 })).Items.ShouldHaveSingleItem();
    }

    /// <summary>Tags written <c>k=v, k2=v2</c>.</summary>
    public static Dictionary<string, string> ParseTagList(string text)
        => text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split('=', 2))
            .ToDictionary(pair => pair[0], pair => pair[1], StringComparer.Ordinal);

    /// <summary>Tags written <c>"k" = "v" and "k2" = "v2"</c>.</summary>
    public static Dictionary<string, string> ParsePairs(string text)
        => PairPattern().Matches(text).ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value, StringComparer.Ordinal);

    private static Dictionary<string, double> ParseMetrics(string text)
        => MetricPattern().Matches(text).ToDictionary(m => m.Groups[1].Value, m => double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture), StringComparer.Ordinal);

    private static void ShouldCarry(JobExecution job, Dictionary<string, string> tags)
    {
        foreach (var (key, value) in tags)
        {
            job.Tags.ShouldContainKeyAndValue(key, value);
        }
    }

    private CronlynException ShouldBeRefused(string code)
    {
        var exception = context.LastException.ShouldBeOfType<CronlynException>();
        exception.Code.ShouldBe(code);
        return exception;
    }

    /// <summary>Enqueues with tags; a refused call is kept for the Then steps.</summary>
    private async Task EnqueueTaggedAsync(string name, Dictionary<string, string> tags)
    {
        try
        {
            await context.EnqueueAsync(name, options: new EnqueueOptions { Tags = tags });
        }
        catch (CronlynException exception)
        {
            context.LastException = exception;
            return;
        }

        await context.WaitUntilIdleAsync();
    }

    private async Task<JobId> ScheduleWithDebounceAsync(string name, int seconds, string key, string pairs)
    {
        context.EnsureJobRegistered(name);
        await context.EnsureStartedAsync();
        var id = await context.Scheduler.ScheduleAsync(
            name, null, context.Clock.GetUtcNow().AddSeconds(seconds),
            new EnqueueOptions { IdempotencyKey = key, Debounce = true, Tags = ParsePairs(pairs) });
        context.LastJobId = id;
        await context.WaitUntilIdleAsync();
        return id;
    }

    private async Task<JobAttempt> AttemptAsync(int number)
        => (await context.JobStorage.GetAttemptsAsync(context.LastJobId!.Value)).Where(a => a.Number == number).ShouldHaveSingleItem();

    [GeneratedRegex(@"""([^""]*)"" = ""([^""]*)""")]
    private static partial Regex PairPattern();

    [GeneratedRegex(@"""([^""]+)"" = ([\d.]+)")]
    private static partial Regex MetricPattern();

    [GeneratedRegex(@"the ""([^""]+)"" job")]
    private static partial Regex JobNamePattern();
}
