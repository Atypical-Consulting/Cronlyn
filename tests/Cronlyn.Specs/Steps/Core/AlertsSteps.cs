using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Cronlyn.Engine;
using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Trace;

namespace Cronlyn.Specs.Steps.Core;

/// <summary>Scenario state of Alerts.feature (Reqnroll creates one per scenario and disposes it).</summary>
public sealed class AlertsState : IDisposable
{
    internal FakeAlertEndpoints? Endpoints { get; set; }
    internal Dictionary<string, Uri> Urls { get; } = [];
    internal HashSet<string> NeverAnswers { get; } = [];
    internal AlertLogs Logs { get; } = new();
    internal ConcurrentQueue<Activity> RecordedActivities { get; } = new();
    internal TracerProvider? Tracing { get; set; }
    internal Task? PendingCall { get; set; }
    internal DateTimeOffset? FirstDeadLetterAt { get; set; }
    internal JobId? SuccessId { get; set; }
    internal List<JobId> Running { get; } = [];
    internal ConcurrentDictionary<JobId, TaskCompletionSource> Gates { get; } = new();

    public void Dispose()
    {
        Tracing?.Dispose();
        foreach (var gate in Gates.Values)
        {
            gate.TrySetResult();
        }
    }
}

/// <summary>Alerts.feature: channels on fake endpoints, the incidents the rules open and recover, delivery, secrets.</summary>
[Binding]
[Scope(Feature = "Alerts")]
public sealed class AlertsSteps(CronlynTestContext context, AlertsState state)
{
    private static readonly TimeZoneInfo Brussels = TimeZoneInfo.FindSystemTimeZoneById("Europe/Brussels");

    // ---------------------------------------------------------------- channels

    [Given(@"^a (Slack|Microsoft Teams|webhook) channel ""([^""]+)"" with a fake (?:webhook|endpoint)(, as the default channel| on every node|)$")]
    public void GivenAChannel(string type, string name, string suffix)
        => AddChannel(type, name, isDefault: suffix == ", as the default channel");

    [Given(@"^a webhook channel ""([^""]+)"" with a fake endpoint and the signing secret ""([^""]+)""$")]
    public void GivenASignedWebhookChannel(string name, string secret) => AddChannel("webhook", name, secret: secret);

    [Given(@"^a Slack channel ""([^""]+)"" whose fake webhook answers HTTP (\d+) twice, then HTTP (\d+)$")]
    public void GivenAChannelThatFailsTwice(string name, int failure, int success)
        => Script(AddChannel("Slack", name), n => n <= 2 ? failure : success);

    [Given(@"^a Slack channel ""([^""]+)"" whose fake webhook answers HTTP (\d+) every time$")]
    public void GivenAChannelThatAlwaysFails(string name, int status) => Script(AddChannel("Slack", name), _ => status);

    [Given(@"^a Slack channel ""([^""]+)"" whose fake webhook never answers$")]
    public void GivenAChannelThatNeverAnswers(string name)
    {
        var url = AddChannel("Slack", name);
        state.NeverAnswers.Add(name);
        Endpoints().Answer[url] = _ => null;
    }

    [Given(@"^a Slack channel ""([^""]+)"" whose fake webhook is ""([^""]+)"" and answers HTTP (\d+)$")]
    public void GivenAChannelAt(string name, string url, int status) => Script(AddChannel("Slack", name, url), _ => status);

    [Given(@"^a Slack channel ""([^""]+)"" whose fake webhook answers HTTP (\d+) to ""([^""]+)""$")]
    public void GivenAChannelThatRedirects(string name, int status, string location)
        => Endpoints().Answer[AddChannel("Slack", name)] = _ => new HttpResponseMessage((HttpStatusCode)status) { Headers = { Location = new Uri(location) } };

    [Given(@"^the ""([^""]+)"" webhook answers HTTP (\d+) once, then HTTP (\d+)$")]
    public void GivenTheWebhookFailsOnce(string name, int failure, int success)
    {
        var url = state.Urls[name];
        var before = Endpoints().To(url).Count;
        Script(url, n => n - before == 1 ? failure : success);
    }

    // ---------------------------------------------------------------- jobs and their rules

    [Given(@"^""([^""]+)"" alerts the channel ""([^""]+)""$")]
    public void GivenAlertsTheChannel(string job, string channel) => Alerting(job, j => j.AlertChannels = [channel]);

    [Given(@"^""([^""]+)"" alerts the channel ""([^""]+)"" after (\d+) dead-lettered executions in a row$")]
    public void GivenAlertsAfter(string job, string channel, int count) => Alerting(job, j =>
    {
        j.AlertChannels = [channel];
        j.FailingAfter = count;
    });

    [Given(@"^""([^""]+)"" alerts the channel ""([^""]+)"" when a run takes longer than (\d+) minutes$")]
    public void GivenAlertsWhenSlow(string job, string channel, int minutes) => Alerting(job, j =>
    {
        j.AlertChannels = [channel];
        j.SlowAfter = TimeSpan.FromMinutes(minutes);
    });

    [Given(@"^""([^""]+)"" allows (\d+) concurrent executions and alerts the channel ""([^""]+)"" when a run takes longer than (\d+) minutes$")]
    public void GivenConcurrentAndAlertsWhenSlow(string job, int concurrency, string channel, int minutes) => Alerting(job, j =>
    {
        j.MaxConcurrency = concurrency;
        j.AlertChannels = [channel];
        j.SlowAfter = TimeSpan.FromMinutes(minutes);
    });

    [Given(@"^""([^""]+)"" must succeed by ""([^""]+)"" in time zone ""([^""]+)"", with a grace of (\d+) minutes$")]
    public void GivenMustSucceedBy(string job, string cron, string timeZone, int minutes)
        => context.RegisterJob(job, j => j.RequireSuccessBy(cron, timeZone, TimeSpan.FromMinutes(minutes)));

    [Given(@"^""([^""]+)"" turns its alerts off$")]
    public void GivenTurnsItsAlertsOff(string job) => Alerting(job, j => j.AlertChannels = []);

    [Given(@"^""([^""]+)"" and ""([^""]+)"" throw an? (\w+) on every attempt$")]
    public void GivenBothThrow(string first, string second, string exception)
    {
        exception.ShouldBe(nameof(HttpRequestException));
        foreach (var job in new[] { first, second })
        {
            Alerting(job, _ => { });
            context.Runs.Throw(job, () => new HttpRequestException("Connection refused"));
        }
    }

    // ---------------------------------------------------------------- history

    [Given(@"^""([^""]+)"" succeeded once on (\S+), then was dead-lettered every day until (\S+)$")]
    public async Task GivenALongStreak(string job, string first, string last)
    {
        var day = DateOnly.Parse(first, CultureInfo.InvariantCulture);
        context.SetCurrentTime(At(day));
        context.Runs.SetBehaviour(job, _ => Task.CompletedTask);
        state.SuccessId = await context.EnqueueAsync(job);
        await context.WaitUntilIdleAsync();
        (await context.JobStorage.GetJobAsync(state.SuccessId.Value))!.State.ShouldBe(JobState.Succeeded);

        context.Runs.Throw(job, () => new HttpRequestException("Connection refused"));
        for (day = day.AddDays(1); day <= DateOnly.Parse(last, CultureInfo.InvariantCulture); day = day.AddDays(1))
        {
            await context.AdvanceToAsync(At(day));
            await DeadLetterAsync(job);
        }

        static DateTimeOffset At(DateOnly day) => new(day.ToDateTime(new TimeOnly(9, 0)), TimeSpan.Zero);
    }

    [When(@"^the daily cleanup deletes the success of (\S+)$")]
    public async Task WhenTheCleanupDeletesTheSuccess(string day)
    {
        _ = day; // the success the Given recorded
        await context.AdvanceAsync(TimeSpan.FromDays(1));
        (await context.JobStorage.GetJobAsync(state.SuccessId!.Value)).ShouldBeNull("Retention did not delete the old success.");
    }

    [Given(@"^""([^""]+)"" succeeds every day at (\d\d:\d\d) Brussels time until (\S+)$")]
    public async Task GivenSucceedsEveryDay(string job, string time, string last)
    {
        await context.EnsureStartedAsync();
        var at = TimeOnly.Parse(time, CultureInfo.InvariantCulture);
        for (var day = DateOnly.FromDateTime(context.Clock.GetUtcNow().UtcDateTime); day <= DateOnly.Parse(last, CultureInfo.InvariantCulture); day = day.AddDays(1))
        {
            var local = day.ToDateTime(at);
            var instant = new DateTimeOffset(local, Brussels.GetUtcOffset(local));
            if (instant >= context.Clock.GetUtcNow())
            {
                await SucceedAtAsync(job, instant);
            }
        }
    }

    [Given(@"^""([^""]+)"" has an open ""Failing"" incident whose opening message was delivered$")]
    public async Task GivenAnOpenFailingIncident(string job)
    {
        // The state the node that opened it left in the storage (AlertMonitor.OpenAsync): the open state under its key, and the claimed counter.
        var storage = context.SharedInMemoryStorage;
        var now = context.Clock.GetUtcNow();
        var id = $"{job}:failing:{JobId.New(context.Clock)}";
        await storage.IncrementCounterAsync($"alert:{job}:failing:opened:0", 1, now.AddDays(7));
        var open = new JsonObject { ["id"] = id, ["kind"] = "Failing", ["jobName"] = job, ["jobId"] = null, ["openedAt"] = now.AddHours(-1).ToString("O", CultureInfo.InvariantCulture) };
        await storage.SetValueAsync(AlertRules.Scope, $"{job}:failing", open.ToJsonString(), null);
    }

    // ---------------------------------------------------------------- executions

    [When(@"^(?:an|another|a third) execution of ""([^""]+)"" is dead-lettered$")]
    public Task WhenAnExecutionIsDeadLettered(string job) => DeadLetterAsync(job);

    [When(@"^an execution of ""([^""]+)"" is dead-lettered at (\S+)$")]
    public async Task WhenAnExecutionIsDeadLetteredAt(string job, string at)
    {
        await context.AdvanceToAsync(CronlynTestContext.ParseTime(at));
        await DeadLetterAsync(job);
        state.FirstDeadLetterAt.ShouldBe(CronlynTestContext.ParseTime(at));
    }

    [When(@"^(\d+) executions of ""([^""]+)"" are dead-lettered$")]
    public async Task WhenExecutionsAreDeadLettered(int count, string job)
    {
        for (var i = 0; i < count; i++)
        {
            await DeadLetterAsync(job);
        }
    }

    [When(@"^(\d+) executions of ""([^""]+)"" are dead-lettered, one on each node$")]
    public async Task WhenExecutionsAreDeadLetteredOnEachNode(int count, string job)
    {
        count.ShouldBe(context.NodeCount);

        // One worker per node, and each run waits until every node has one: then they all fail at once, each node recording its own dead letter.
        context.NodeConfiguration.Add((_, cronlyn) => cronlyn.Node.Workers = 1);
        var release = new TaskCompletionSource();
        context.Runs.SetBehaviour(job, async run =>
        {
            await run.BlockOn(release.Task);
            throw new HttpRequestException("Connection refused");
        });
        await context.EnsureStartedAsync();
        var ids = new List<JobId>();
        for (var i = 0; i < count; i++)
        {
            ids.Add(await context.Nodes[i].Scheduler.EnqueueAsync(job));
        }

        await context.WaitUntilIdleAsync();
        await context.UntilAsync(
            () => Task.FromResult(context.Runs.Of(job).Select(r => r.Node).Distinct().Count() == count),
            $"each node runs one execution of '{job}'");
        release.SetResult();
        await context.WaitUntilIdleAsync();
        foreach (var id in ids)
        {
            (await context.JobStorage.GetJobAsync(id))!.State.ShouldBe(JobState.DeadLettered);
        }
    }

    [When(@"^an execution of each is dead-lettered$")]
    public async Task WhenAnExecutionOfEachIsDeadLettered()
    {
        foreach (var job in context.RegisteredJobNames.ToList())
        {
            await DeadLetterAsync(job);
        }
    }

    [When(@"^""([^""]+)"" stops throwing and an execution of it succeeds$")]
    public Task WhenItStopsThrowingAndSucceeds(string job)
    {
        context.Runs.SetBehaviour(job, _ => Task.CompletedTask);
        return SucceedAtAsync(job, context.Clock.GetUtcNow().AddSeconds(1));
    }

    [Given(@"^""([^""]+)"" is enqueued and succeeds at (\S+)$")]
    [When(@"^""([^""]+)"" is enqueued and succeeds at (\S+)$")]
    public Task WhenIsEnqueuedAndSucceedsAt(string job, string at) => SucceedAtAsync(job, CronlynTestContext.ParseTime(at));

    [When(@"^an execution of ""([^""]+)"" succeeds at (\S+)$")]
    public Task WhenAnExecutionSucceedsAt(string job, string at) => SucceedAtAsync(job, CronlynTestContext.ParseTime(at));

    [When(@"^an execution of ""([^""]+)"" has been running for (\d+) minutes and (\d+) seconds$")]
    public async Task WhenAnExecutionHasBeenRunningFor(string job, int minutes, int seconds)
    {
        var started = (await StartRunsAsync(job, 1))[0];
        await RunClockToAsync(started.StartedAt + TimeSpan.FromMinutes(minutes) + TimeSpan.FromSeconds(seconds));
    }

    [When(@"^it has been running for (\d+) minutes$")]
    public Task WhenItHasBeenRunningFor(int minutes) => RunClockToAsync(Run(0).StartedAt + TimeSpan.FromMinutes(minutes));

    [When(@"^(\d+) executions of ""([^""]+)"" have been running for (\d+) minutes$")]
    public async Task WhenExecutionsHaveBeenRunningFor(int count, string job, int minutes)
    {
        var runs = await StartRunsAsync(job, count);
        await RunClockToAsync(runs.Max(r => r.StartedAt) + TimeSpan.FromMinutes(minutes));
    }

    [When(@"^the execution succeeds after (\d+) minutes$")]
    public async Task WhenTheExecutionSucceedsAfter(int minutes)
    {
        await RunClockToAsync(Run(0).StartedAt + TimeSpan.FromMinutes(minutes));
        await EndRunAsync(0);
    }

    [When(@"^the first execution succeeds$")]
    public Task WhenTheFirstExecutionSucceeds() => EndRunAsync(0);

    // ---------------------------------------------------------------- test alerts and registration

    [When(@"^I send a test alert to ""([^""]+)"" through AlertService$")]
    public async Task WhenISendATestAlert(string channel)
    {
        await context.EnsureStartedAsync();
        var call = context.FirstNode.Services.GetRequiredService<AlertService>().SendTestAsync(channel);
        if (state.NeverAnswers.Contains(channel))
        {
            // The channel holds the post open: the call ends when the clock passes its timeout (a later step), so it is awaited there.
            state.PendingCall = call;
            await context.UntilAsync(() => Task.FromResult(Endpoints().To(state.Urls[channel]).Count == 1), $"'{channel}' received the post");
            return;
        }

        try
        {
            await call;
        }
        catch (Exception exception)
        {
            context.LastException = exception;
        }
    }

    [When(@"^the application registers a Slack channel ""([^""]+)"" with the webhook ""([^""]+)""$")]
    public Task WhenTheApplicationRegistersAChannel(string name, string url)
    {
        context.CronlynConfiguration.Add(cronlyn => cronlyn.AddAlerts(alerts => alerts.AddSlack(name, url)));
        return StartAsync();
    }

    [When(@"^the application registers ""([^""]+)"" with the alert channel ""([^""]+)""$")]
    public Task WhenTheApplicationRegistersAJobWithAChannel(string job, string channel)
    {
        context.RegisterJob(job, j => j.AlertChannels = [channel]);
        return StartAsync();
    }

    [Given(@"^HttpClient tracing is recorded with OpenTelemetry's default sampler$")]
    public void GivenHttpClientTracingIsRecorded()
    {
        // No sampler set: the SDK's default, ParentBased(AlwaysOn). Only the recorded spans reach the processor's exporters.
        state.Tracing = Sdk.CreateTracerProviderBuilder()
            .AddSource("System.Net.Http", CronlynTelemetry.ActivitySourceName)
            .AddProcessor(new RecordingProcessor(state.RecordedActivities))
            .Build();
    }

    // ---------------------------------------------------------------- what the channels received

    [Then(@"^the ""([^""]+)"" (?:webhook|endpoint) has (?:still )?received (\d+) (?:message|post|adaptive card)s?$")]
    public async Task ThenTheWebhookHasReceived(string channel, int count) => (await PostsAsync(channel)).Count.ShouldBe(count);

    [Then(@"^the ""([^""]+)"" webhook has received no message$")]
    public async Task ThenTheWebhookHasReceivedNoMessage(string channel) => (await PostsAsync(channel)).ShouldBeEmpty();

    [Then(@"^the ""([^""]+)"" endpoint has received exactly (\d+) post$")]
    public async Task ThenTheEndpointHasReceivedExactly(string channel, int count) => (await PostsAsync(channel)).Count.ShouldBe(count);

    [Then(@"^that message says ""([^""]+)"" is failing, with the last error ""([^""]+)""$")]
    public async Task ThenThatMessageSaysFailing(string job, string error)
    {
        var text = Text((await PostsAsync(state.Urls.Keys.Single()))[^1]);
        text.ShouldStartWith($"{job} is failing: its last execution was dead-lettered ({error}: ");
    }

    [Then(@"^the ""([^""]+)"" webhook has received (\d+) (messages|adaptive cards), the (?:second|third) saying ""([^""]+)"" recovered$")]
    public async Task ThenTheLastSaysRecovered(string channel, int count, string kind, string job)
    {
        var posts = await PostsAsync(channel);
        posts.Count.ShouldBe(count);
        Check(posts[^1], kind);
        Text(posts[^1]).ShouldStartWith($"{job} recovered");
    }

    [Then(@"^within (\d+) seconds the ""([^""]+)"" webhook has received (\d+) (messages|adaptive cards), the second saying ""([^""]+)"" recovered$")]
    public async Task ThenWithinSecondsTheLastSaysRecovered(int seconds, string channel, int count, string kind, string job)
    {
        var since = context.Clock.GetUtcNow();
        await context.AdvanceAsync(TimeSpan.FromSeconds(seconds));
        await ThenTheLastSaysRecovered(channel, count, kind, job);
        (await PostsAsync(channel))[^1].At.ShouldBeLessThanOrEqualTo(since.AddSeconds(seconds));
    }

    [Then(@"^the ""([^""]+)"" webhook has received 1 message saying ""([^""]+)"" failed (\d+) times in a row$")]
    public async Task ThenTheMessageSaysFailedTimes(string channel, string job, int count)
        => Text((await PostsAsync(channel)).ShouldHaveSingleItem()).ShouldStartWith($"{job} is failing: it failed {count} times in a row (last error: System.Net.Http.HttpRequestException: ");

    [Then(@"^the ""([^""]+)"" webhook has received 1 message in all, sent when the first execution was dead-lettered$")]
    public async Task ThenOneMessageInAll(string channel)
        => (await PostsAsync(channel)).ShouldHaveSingleItem().At.ShouldBe(state.FirstDeadLetterAt!.Value);

    [Then(@"^the ""([^""]+)"" webhook has received 1 (message|adaptive card) saying ""([^""]+)"" missed its deadline of (.+)$")]
    public async Task ThenTheMessageSaysMissedDeadline(string channel, string kind, string job, string deadline)
    {
        var post = (await PostsAsync(channel)).ShouldHaveSingleItem();
        Check(post, kind + "s");
        Text(post).ShouldBe($"{job} missed its deadline of {deadline}.");
    }

    [Then(@"^the ""([^""]+)"" webhook has received 1 message saying ""([^""]+)"" has not succeeded for (\d+) hours$")]
    public async Task ThenTheMessageSaysNoRecentSuccess(string channel, string job, int hours)
        => Text((await PostsAsync(channel)).ShouldHaveSingleItem()).ShouldBe($"{job} has not succeeded for {hours} hours.");

    [Then(@"^the ""([^""]+)"" webhook has received 1 message naming the execution and its limit of (\d+) minutes$")]
    public async Task ThenTheMessageNamesTheSlowExecution(string channel, int minutes)
        => Text((await PostsAsync(channel)).ShouldHaveSingleItem())
            .ShouldBe($"The execution {Run(0).JobId} of {Run(0).JobName} has been running for longer than its limit of {minutes} minutes.");

    [Then(@"^the ""([^""]+)"" webhook has received 2 messages, the second saying the execution finished after (\d+) minutes$")]
    public async Task ThenTheSecondSaysFinished(string channel, int minutes)
    {
        var posts = await PostsAsync(channel);
        posts.Count.ShouldBe(2);
        Text(posts[1]).ShouldBe($"The execution {Run(0).JobId} of {Run(0).JobName} finished after {minutes} minutes.");
    }

    [Then(@"^the ""([^""]+)"" webhook has received 2 messages, one naming each execution$")]
    public async Task ThenOneMessagePerExecution(string channel)
    {
        var texts = (await PostsAsync(channel)).Select(Text).ToList();
        texts.Count.ShouldBe(2);
        foreach (var id in state.Running)
        {
            texts.ShouldContain(t => t.StartsWith($"The execution {id} of ", StringComparison.Ordinal) && t.EndsWith("its limit of 30 minutes.", StringComparison.Ordinal));
        }
    }

    [Then(@"^the ""([^""]+)"" webhook has received 3 messages, the third saying the first execution finished$")]
    public async Task ThenTheThirdSaysTheFirstFinished(string channel)
    {
        var posts = await PostsAsync(channel);
        posts.Count.ShouldBe(3);
        Text(posts[2]).ShouldStartWith($"The execution {state.Running[0]} of {Run(0).JobName} finished after ");
    }

    [Then(@"^its JSON body has ""event"" = ""([^""]+)"", ""kind"" = ""([^""]+)"" and ""jobName"" = ""([^""]+)""$")]
    public void ThenItsJsonBodyHas(string @event, string kind, string jobName)
    {
        var body = JsonNode.Parse(Endpoints().Posts.ShouldHaveSingleItem().Body)!;
        ((string?)body["event"], (string?)body["kind"], (string?)body["jobName"]).ShouldBe((@event, kind, jobName));
    }

    [Then(@"^the post's JSON body has ""event"" = ""([^""]+)"" and ""sentAt"" = ""([^""]+)""$")]
    public void ThenThePostsJsonBodyHas(string @event, string sentAt)
    {
        var body = JsonNode.Parse(Endpoints().Posts.ShouldHaveSingleItem().Body)!;
        ((string?)body["event"], (string?)body["sentAt"]).ShouldBe((@event, sentAt));
    }

    [Then(@"^the post carries the header ""([^""]+)"" = ""sha256="" followed by the lowercase hex HMAC-SHA256 of its body with the key ""([^""]+)""$")]
    public void ThenThePostIsSigned(string header, string key)
    {
        var post = Endpoints().Posts.ShouldHaveSingleItem();
        post.Headers[header].ShouldBe("sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(post.Body))));
    }

    [Then(@"^the ""([^""]+)"" webhook has received the same message (\d+) times, at (.+)$")]
    public async Task ThenTheSameMessageAt(string channel, int count, string times)
    {
        var posts = await PostsAsync(channel);
        posts.Select(p => p.Body).Distinct().ShouldHaveSingleItem();
        posts.Select(p => p.At).ShouldBe(Times(times));
        posts.Count.ShouldBe(count);
    }

    [Then(@"^the ""([^""]+)"" webhook has received the recovery message (\d+) times, at (.+)$")]
    public async Task ThenTheRecoveryMessageAt(string channel, int count, string times)
    {
        var posts = await PostsAsync(channel);
        posts.Select(p => p.Body).Distinct().ShouldHaveSingleItem();
        Text(posts[0]).ShouldContain("recovered");
        posts.Select(p => p.At).ShouldBe(Times(times));
        posts.Count.ShouldBe(count);
    }

    [Then(@"^the ""([^""]+)"" webhook has received the message (\d+) times, the last at (\S+)$")]
    public async Task ThenTheMessageTimesTheLastAt(string channel, int count, string last)
    {
        var posts = await PostsAsync(channel);
        posts.Count.ShouldBe(count);
        posts.Select(p => p.Body).Distinct().ShouldHaveSingleItem();
        posts[^1].At.ShouldBe(Times(last)[0]);
    }

    [Then(@"^Cronlyn logs the warning ""([^""]+)"" (\d+) times, naming the channel ""([^""]+)"" and the status (\d+)$")]
    public void ThenCronlynLogsTheWarning(string eventName, int count, string channel, int status)
    {
        var entries = state.Logs.Entries.Where(e => e.EventName == eventName).ToList();
        entries.Count.ShouldBe(count);
        entries.ShouldAllBe(e => e.Level == LogLevel.Warning && e.Message.StartsWith($"The alert channel {channel} refused a message (HTTP {status})", StringComparison.Ordinal));
    }

    [Then(@"^Cronlyn logs the error ""([^""]+)"" once, naming the channel ""([^""]+)""$")]
    public void ThenCronlynLogsTheError(string eventName, string channel)
    {
        var entry = state.Logs.Entries.Where(e => e.EventName == eventName).ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Error);
        entry.Message.ShouldStartWith($"The alert channel {channel} ");
    }

    [Then(@"^the ""([^""]+)"" webhook has received 1 message, about ""([^""]+)""$")]
    public async Task ThenOneMessageAbout(string channel, string job)
        => Text((await PostsAsync(channel)).ShouldHaveSingleItem()).ShouldStartWith($"{job} is failing");

    [Then(@"^the ""([^""]+)"" webhook has received 1 message saying it is a test from Cronlyn$")]
    public async Task ThenOneTestMessage(string channel)
        => Text((await PostsAsync(channel)).ShouldHaveSingleItem()).ShouldBe("This is a test alert from Cronlyn: the channel works.");

    [Then(@"^nothing was posted to ""([^""]+)""$")]
    public void ThenNothingWasPostedTo(string url)
    {
        Endpoints().To(new Uri(url)).ShouldBeEmpty();

        // The fake answers in place of the real handler: the real one must not follow a redirect either.
        using var handler = new AlertTransport().CreateHandler();
        handler.ShouldBeOfType<SocketsHttpHandler>().AllowAutoRedirect.ShouldBeFalse();
    }

    // ---------------------------------------------------------------- health, audit, errors, secrets

    [Then(@"^the scheduler health lists (a|no) ""([^""]+)"" item for ""([^""]+)""$")]
    public async Task ThenTheSchedulerHealthLists(string presence, string kind, string job)
    {
        var items = (await HealthAsync()).Where(i => i.Kind == Enum.Parse<HealthItemKind>(kind) && i.Target == job).ToList();
        items.Count.ShouldBe(presence == "a" ? 1 : 0);
    }

    [Then(@"^the scheduler health lists a ""Slow"" item for that execution$")]
    public async Task ThenTheSchedulerHealthListsSlow()
        => (await HealthAsync()).Where(i => i.Kind == HealthItemKind.Slow).ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            i => i.Target.ShouldBe(Run(0).JobName),
            i => i.Count.ShouldBe(1),
            i => i.Message.ShouldContain(Run(0).JobId.ToString()));

    [Then(@"^the scheduler health still lists a ""Slow"" item for the second execution$")]
    public async Task ThenTheSchedulerHealthStillListsSlow()
        => (await HealthAsync()).Where(i => i.Kind == HealthItemKind.Slow).ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            i => i.Count.ShouldBe(1),
            i => i.Message.ShouldContain(state.Running[1].ToString()));

    [Then(@"^the action is recorded in the audit log as ""([^""]+)"" with the target ""([^""]+)""$")]
    public async Task ThenRecordedInTheAuditLogAs(string action, string target)
    {
        var entry = (await context.JobStorage.QueryAuditAsync(new AuditQuery { Target = target })).Items.ShouldHaveSingleItem();
        (entry.Action, entry.Source, entry.Succeeded).ShouldBe((action, "code", true));
        entry.Actor.ShouldNotBeNullOrEmpty();
    }

    [Then(@"^the call throws a CronlynException with code ""([^""]+)"" naming the channel ""([^""]+)"" and saying it got no answer within (\d+) seconds$")]
    public async Task ThenTheCallTimedOut(string code, string channel, int seconds)
    {
        var exception = await CallExceptionAsync();
        exception.Code.ShouldBe(code);
        exception.Message.ShouldBe($"The alert channel '{channel}' got no answer within {seconds} seconds.");
    }

    [Then(@"^the call throws a CronlynException with code ""([^""]+)"" naming the channel ""([^""]+)"" and the status (\d+)$")]
    public async Task ThenTheCallWasRefused(string code, string channel, int status)
    {
        var exception = await CallExceptionAsync();
        exception.Code.ShouldBe(code);
        exception.Message.ShouldBe($"The alert channel '{channel}' answered HTTP {status}.");
    }

    [Then(@"^neither the exception, the audit log, Cronlyn's logs nor any recorded Activity tag contain ""([^""]+)""$")]
    public async Task ThenTheSecretAppearsNowhere(string secret)
    {
        (await CallExceptionAsync()).ToString().ShouldNotContain(secret);
        var audit = (await context.JobStorage.QueryAuditAsync(new AuditQuery())).Items;
        audit.ShouldNotBeEmpty();
        foreach (var entry in audit)
        {
            $"{entry.Action} {entry.Target} {entry.Arguments} {entry.Result}".ShouldNotContain(secret);
        }

        foreach (var log in state.Logs.Entries)
        {
            $"{log.Message} {log.Exception}".ShouldNotContain(secret);
        }

        state.Tracing!.ForceFlush();
        foreach (var activity in state.RecordedActivities)
        {
            foreach (var (key, value) in activity.TagObjects)
            {
                $"{key}={value}".ShouldNotContain(secret);
            }
        }
    }

    [Then(@"^the application fails to start with a CronlynException ""([^""]+)"" saying the webhook of ""([^""]+)"" must use HTTPS$")]
    public void ThenTheStartFailsForHttp(string code, string channel)
    {
        var exception = context.LastException.ShouldBeOfType<CronlynException>();
        exception.Code.ShouldBe(code);
        exception.Message.ShouldStartWith($"The webhook of '{channel}' must use HTTPS");
    }

    [Then(@"^the application fails to start with a CronlynException ""([^""]+)"" naming the channel ""([^""]+)"" and the job ""([^""]+)""$")]
    public void ThenTheStartFailsForAnUnknownChannel(string code, string channel, string job)
    {
        var exception = context.LastException.ShouldBeOfType<CronlynException>();
        exception.Code.ShouldBe(code);
        exception.Message.ShouldBe($"The job '{job}' alerts the channel '{channel}', which is not registered.");
    }

    // ---------------------------------------------------------------- helpers

    private FakeAlertEndpoints Endpoints()
    {
        if (state.Endpoints is { } existing)
        {
            return existing;
        }

        var fake = state.Endpoints = new FakeAlertEndpoints(() => context.Clock);
        context.ServiceConfiguration.Add(services =>
        {
            services.Replace(ServiceDescriptor.Singleton<AlertTransport>(fake));
            services.AddSingleton<ILoggerProvider>(state.Logs);
            services.AddHealthChecks().AddCronlyn();
        });
        return fake;
    }

    private Uri AddChannel(string type, string name, string? url = null, string? secret = null, bool isDefault = false)
    {
        Endpoints();
        var uri = new Uri(url ?? $"https://alerts.example.com/{type.Replace(' ', '-').ToLowerInvariant()}/{name}");
        state.Urls[name] = uri;
        context.CronlynConfiguration.Add(cronlyn => cronlyn.AddAlerts(alerts =>
        {
            _ = type switch
            {
                "Slack" => alerts.AddSlack(name, uri.ToString()),
                "Microsoft Teams" => alerts.AddTeams(name, uri.ToString()),
                _ => alerts.AddWebhook(name, uri.ToString(), secret),
            };
            if (isDefault)
            {
                alerts.DefaultChannels = [.. alerts.DefaultChannels, name];
            }
        }));
        return uri;
    }

    private void Script(Uri url, Func<int, int> status) => Endpoints().Answer[url] = n => new HttpResponseMessage((HttpStatusCode)status(n));

    /// <summary>Registers a job whose alerts the scenario watches. One attempt: an execution is dead-lettered the moment it fails, so a step can say when.</summary>
    private void Alerting(string job, Action<JobBuilder<JsonObject?>> configure) => context.RegisterJob(job, j =>
    {
        j.Retry = RetryPolicy.Exponential(1, TimeSpan.FromSeconds(1));
        configure(j);
    });

    private async Task DeadLetterAsync(string job)
    {
        await context.EnsureStartedAsync();

        // Executions created at the same instant tie on their creation time, and the rules read "the last executions" by it.
        if (await context.FindLatestJobAsync(job) is { } previous && previous.CreatedAt >= context.Clock.GetUtcNow())
        {
            await context.AdvanceAsync(TimeSpan.FromSeconds(1));
        }

        var id = await context.EnqueueAsync(job);
        await context.RunPendingAsync();
        var execution = await context.JobStorage.GetJobAsync(id);
        execution!.State.ShouldBe(JobState.DeadLettered);
        state.FirstDeadLetterAt ??= execution.FinishedAt;
    }

    private async Task SucceedAtAsync(string job, DateTimeOffset at)
    {
        await context.EnsureStartedAsync();
        if (at > context.Clock.GetUtcNow())
        {
            await context.AdvanceToAsync(at);
        }

        var id = await context.EnqueueAsync(job);
        await context.WaitUntilIdleAsync();
        (await context.JobStorage.GetJobAsync(id))!.State.ShouldBe(JobState.Succeeded);
    }

    /// <summary>Starts <paramref name="count"/> executions that run until the scenario ends them (<see cref="EndRunAsync"/>).</summary>
    private async Task<IReadOnlyList<TestRun>> StartRunsAsync(string job, int count)
    {
        context.Runs.SetBehaviour(job, run => run.BlockOn(state.Gates.GetOrAdd(run.JobId, _ => new TaskCompletionSource()).Task));
        for (var i = 0; i < count; i++)
        {
            state.Running.Add(await context.EnqueueAsync(job));
        }

        await context.WaitUntilIdleAsync();
        var runs = new List<TestRun>();
        foreach (var id in state.Running)
        {
            runs.Add(await context.Runs.WaitForRunAsync(r => r.JobId == id));
        }

        return runs;
    }

    private TestRun Run(int index) => context.Runs.All.Single(r => r.JobId == state.Running[index]);

    private async Task EndRunAsync(int index)
    {
        state.Gates.GetOrAdd(state.Running[index], _ => new TaskCompletionSource()).SetResult();
        await context.WaitUntilIdleAsync();
        (await context.JobStorage.GetJobAsync(state.Running[index]))!.State.ShouldBe(JobState.Succeeded);
    }

    /// <summary>Moves the clock a minute at a time, as real time passes while a run holds its lease.</summary>
    private async Task RunClockToAsync(DateTimeOffset target)
    {
        while (context.Clock.GetUtcNow() < target)
        {
            var next = context.Clock.GetUtcNow().AddMinutes(1);
            await context.AdvanceToAsync(next < target ? next : target);
        }
    }

    private async Task StartAsync()
    {
        try
        {
            await context.EnsureStartedAsync();
        }
        catch (Exception exception)
        {
            context.LastException = exception;
        }
    }

    private async Task<IReadOnlyList<FakePost>> PostsAsync(string channel)
    {
        await context.WaitUntilIdleAsync();
        return Endpoints().To(state.Urls[channel]);
    }

    /// <summary>What <see cref="IJobScheduler.GetHealthAsync"/> reports: the alert rules' items as the dashboard, MCP and the HTTP API show them.</summary>
    private async Task<IReadOnlyList<HealthItem>> HealthAsync()
    {
        await context.WaitUntilIdleAsync();
        return (await context.Scheduler.GetHealthAsync()).Items;
    }

    private async Task<CronlynException> CallExceptionAsync()
    {
        if (state.PendingCall is { } pending)
        {
            state.PendingCall = null;
            try
            {
                await pending;
            }
            catch (Exception exception)
            {
                context.LastException = exception;
            }
        }

        return context.LastException.ShouldBeOfType<CronlynException>();
    }

    private List<DateTimeOffset> Times(string list)
    {
        var day = context.Clock.GetUtcNow().UtcDateTime.Date;
        return [.. list.Replace(" and ", ", ", StringComparison.Ordinal).Split(", ").Select(t => new DateTimeOffset(day + TimeSpan.Parse(t, CultureInfo.InvariantCulture), TimeSpan.Zero))];
    }

    private static string Text(FakePost post)
    {
        var body = JsonNode.Parse(post.Body)!;
        return (string?)body["text"] ?? (string?)body["attachments"]?[0]?["content"]?["body"]?[0]?["text"] ?? (string?)body["message"] ?? "";
    }

    /// <summary>Slack posts <c>{"text"}</c>; Teams posts one Adaptive Card.</summary>
    private static void Check(FakePost post, string kind)
    {
        var body = JsonNode.Parse(post.Body)!;
        if (kind == "adaptive cards")
        {
            ((string?)body["attachments"]?[0]?["contentType"]).ShouldBe("application/vnd.microsoft.card.adaptive");
            ((string?)body["attachments"]?[0]?["content"]?["type"]).ShouldBe("AdaptiveCard");
        }
        else
        {
            ((string?)body["text"]).ShouldNotBeNull();
        }
    }

    /// <summary>Keeps the spans the SDK recorded, as an exporter would receive them.</summary>
    private sealed class RecordingProcessor(ConcurrentQueue<Activity> recorded) : BaseProcessor<Activity>
    {
        public override void OnEnd(Activity data)
        {
            if (data.Recorded)
            {
                recorded.Enqueue(data);
            }
        }
    }
}

/// <summary>Captures log lines with their level and event name.</summary>
internal sealed class AlertLogs : ILoggerProvider
{
    public ConcurrentQueue<AlertLog> Entries { get; } = new();

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void Dispose()
    {
    }

    private sealed class Logger(AlertLogs logs, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => logs.Entries.Enqueue(new AlertLog(category, logLevel, eventId.Name, formatter(state, exception), exception?.ToString()));
    }
}

internal sealed record AlertLog(string Category, LogLevel Level, string? EventName, string Message, string? Exception);
