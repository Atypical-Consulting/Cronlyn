using System.Diagnostics;
using System.Globalization;
using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;

namespace Cronlyn.Specs.Steps.Core;

/// <summary>CORE: Observability.feature.</summary>
[Binding]
public sealed class ObservabilitySteps(CronlynTestContext context, CoreState state)
{
    private const string TracedJob = "traced-job";
    private static readonly string[] MetricJobs = ["metrics-ok", "metrics-failing"];

    [Given(@"^a job is enqueued while the current trace id is ""([0-9a-f]{32})""$")]
    public async Task GivenAJobIsEnqueuedInATrace(string traceId)
    {
        // node-1 enqueues; only node-2 has the role the job requires, so it runs "on another node".
        context.NodeCount = 2;
        context.RegisterJob(TracedJob, job => job.RequireRole("worker"));
        context.NodeConfiguration.Add((index, cronlyn) => cronlyn.Node.Roles = index == 1 ? ["worker"] : []);
        state.ListenToActivities();
        await context.EnsureStartedAsync();

        using var request = new Activity("POST /orders");
        request.SetParentId(ActivityTraceId.CreateFromString(traceId), ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded);
        request.Start();
        context.LastJobId = await context.Scheduler.EnqueueAsync(TracedJob);
        request.Stop();
    }

    [When(@"^the job runs later on another node$")]
    public async Task WhenTheJobRunsOnAnotherNode()
    {
        await context.WaitUntilIdleAsync();
        context.Runs.Of(TracedJob).ShouldHaveSingleItem().Node.ShouldBe("node-2");
    }

    [Then(@"^the job span has a link to trace ""([0-9a-f]{32})""$")]
    public void ThenTheJobSpanHasALink(string traceId)
    {
        var span = state.Activities.Where(a => a.GetTagItem("cronlyn.job.id") as string == context.LastJobId.ToString()).ShouldHaveSingleItem();
        span.Links.ShouldContain(link => link.Context.TraceId.ToHexString() == traceId);
        span.TraceId.ToHexString().ShouldNotBe(traceId); // a link, not a parent
    }

    [Then(@"^the job span is named ""([^""]+)"", with ""cronlyn\.job\.attempt"" (\d+) and ""cronlyn\.job\.outcome"" ""([^""]+)""$")]
    public void ThenTheJobSpanIsNamed(string name, int attempt, string outcome)
    {
        var span = state.Activities.Where(a => a.GetTagItem("cronlyn.job.id") as string == context.LastJobId.ToString()).ShouldHaveSingleItem();
        span.OperationName.ShouldBe(name);
        span.GetTagItem("cronlyn.job.attempt").ShouldBe(attempt);
        span.GetTagItem("cronlyn.job.outcome").ShouldBe(outcome);
    }

    [When(@"^jobs run$")]
    public async Task WhenJobsRun()
    {
        context.RegisterJob(MetricJobs[0]);
        context.RegisterJob(MetricJobs[1], job => job.Retry = RetryPolicy.Exponential(1, TimeSpan.FromSeconds(1)));
        context.Runs.Throw(MetricJobs[1], () => new InvalidOperationException("Simulated failure."));
        var listener = state.ListenToMetrics();
        foreach (var name in MetricJobs)
        {
            await context.EnqueueAsync(name);
        }

        await context.WaitUntilIdleAsync();
        listener.RecordObservableInstruments();
    }

    [Then(@"^the meter ""([^""]+)"" publishes (.+)$")]
    public void ThenTheMeterPublishes(string meter, string list)
    {
        meter.ShouldBe(CronlynTelemetry.MeterName);
        foreach (var instrument in list.Split('"').Where((_, i) => i % 2 == 1))
        {
            OurMeasurements().ShouldContain(m => m.Instrument == instrument);
        }
    }

    [Then(@"^each metric is tagged with the job name and the queue$")]
    public void ThenEachMetricIsTagged()
    {
        // Every measurement of the standard metrics, from any node of the process: none may lack the job name or the queue.
        string[] standard = [CronlynTelemetry.JobsExecuted, CronlynTelemetry.JobsFailed, CronlynTelemetry.JobsDuration, CronlynTelemetry.QueueDepth];
        var all = state.Measurements.Where(m => standard.Contains(m.Instrument)).ToList();
        foreach (var m in all)
        {
            (m.Tags.GetValueOrDefault(CronlynTelemetry.JobNameTag) as string).ShouldNotBeNullOrEmpty($"{m.Instrument} has no job name tag.");
            (m.Tags.GetValueOrDefault(CronlynTelemetry.QueueNameTag) as string).ShouldNotBeNullOrEmpty($"{m.Instrument} has no queue tag.");
        }

        // This scenario's jobs, in the default queue, on every standard metric.
        var ours = OurMeasurements().ToList();
        foreach (var instrument in standard)
        {
            ours.ShouldContain(m => m.Instrument == instrument);
        }
        foreach (var m in ours)
        {
            m.Tags[CronlynTelemetry.QueueNameTag].ShouldBe("default");
        }
        foreach (var job in MetricJobs)
        {
            ours.ShouldContain(m => m.Instrument == CronlynTelemetry.JobsExecuted && (string?)m.Tags[CronlynTelemetry.JobNameTag] == job);
        }
        ours.ShouldContain(m => m.Instrument == CronlynTelemetry.JobsFailed && (string?)m.Tags[CronlynTelemetry.JobNameTag] == MetricJobs[1]);
    }

    [Given(@"^""([^""]+)"" must succeed within (\d+) hours$")]
    public void GivenMustSucceedWithin(string name, int hours)
        => context.RegisterJob(name, job => job.RequireSuccessWithin(TimeSpan.FromHours(hours)));

    [Given(@"^Cronlyn health checks are registered$")]
    public void GivenHealthChecksAreRegistered() => context.ServiceConfiguration.Add(services => services.AddHealthChecks().AddCronlyn());

    [When(@"^the storage provider is unreachable$")]
    public Task WhenTheStorageIsUnreachable()
    {
        context.Storage = cronlyn =>
        {
            cronlyn.Services.RemoveAll<IJobStorage>();
            cronlyn.Services.AddSingleton(UnreachableStorage.Wrap(context.SharedInMemoryStorage));
        };
        return context.EnsureStartedAsync();
    }

    [Then(@"^the ""([^""]+)"" health check reports ""([^""]+)""$")]
    public async Task ThenTheHealthCheckReports(string check, string status)
    {
        var report = await context.FirstNode.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync();
        report.Entries[check].Status.ShouldBe(Enum.Parse<HealthStatus>(status));
    }

    [Then(@"^the ""([^""]+)"" health check reports ""([^""]+)"", naming ""([^""]+)""$")]
    public async Task ThenTheHealthCheckReportsNaming(string check, string status, string named)
    {
        var report = await context.FirstNode.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync();
        report.Entries[check].Status.ShouldBe(Enum.Parse<HealthStatus>(status));
        report.Entries[check].Description.ShouldNotBeNull().ShouldContain($"'{named}'", Case.Sensitive);
    }

    [Then(@"^the scheduler health lists a ""([^""]+)"" item for ""([^""]+)"" saying ""([^""]+)""$")]
    public async Task ThenTheSchedulerHealthListsSaying(string kind, string target, string text)
    {
        var item = (await HealthItemsAsync(kind, target)).ShouldHaveSingleItem();
        item.Message.ShouldContain($"'{target}'", Case.Sensitive);
        item.Message.ShouldContain(text, Case.Sensitive);
    }

    /// <summary>The same text as in Alerts.feature (<c>AlertsSteps</c>, scoped there), for this feature.</summary>
    [Then(@"^the scheduler health lists (a|no) ""([^""]+)"" item for ""([^""]+)""$")]
    [Scope(Feature = "Observability")]
    public async Task ThenTheSchedulerHealthLists(string presence, string kind, string target)
        => (await HealthItemsAsync(kind, target)).Count.ShouldBe(presence == "a" ? 1 : 0);

    private async Task<List<HealthItem>> HealthItemsAsync(string kind, string target)
    {
        await context.WaitUntilIdleAsync();
        var health = await context.Scheduler.GetHealthAsync();
        return [.. health.Items.Where(i => i.Kind == Enum.Parse<HealthItemKind>(kind) && i.Target == target)];
    }

    [When(@"^a job logs through ILogger$")]
    public async Task WhenAJobLogs()
    {
        context.ServiceConfiguration.Add(services => services.AddSingleton<ILoggerProvider>(state.Logs));
        context.Runs.SetBehaviour(CronlynTestContext.DefaultJobName, run =>
        {
            var logger = run.Context.Services.GetRequiredService<ILogger<TestJob>>();
            logger.LogInformation("Importing {Count} items", 3);
            logger.LogWarning("Item {Id} skipped", 7);
            return Task.CompletedTask;
        });
        await context.EnqueueAsync(CronlynTestContext.DefaultJobName);
        await context.WaitUntilIdleAsync();
    }

    [Then(@"^each log entry includes the job id, job name and attempt number$")]
    public async Task ThenEachLogEntryIncludesTheScope()
    {
        var entries = state.Logs.Entries.Where(e => e.Category == typeof(TestJob).FullName).ToList();
        entries.Count.ShouldBe(2);
        foreach (var entry in entries)
        {
            entry.Scope["JobId"].ShouldBe(context.LastJobId.ToString());
            entry.Scope["JobName"].ShouldBe(CronlynTestContext.DefaultJobName);
            entry.Scope["Attempt"].ShouldBe(1);
        }

        // The same lines are stored with the execution, for the dashboard and failure diagnosis.
        var stored = await context.JobStorage.GetLogsAsync(context.LastJobId!.Value);
        stored.ShouldContain(l => l.Message == "Importing 3 items" && l.Attempt == 1);
    }

    // ---------------------------------------------------------------- secrets in a failure

    private const string Password = "Hunter2-span-secret";

    [Given(@"^""([^""]+)"" throws an exception whose message holds a connection string with a password$")]
    public void GivenAJobThrowsWithASecret(string name)
    {
        context.RegisterJob(name, job => job.Retry = RetryPolicy.Exponential(1, TimeSpan.FromSeconds(1)));
        context.Runs.Throw(name, () => new InvalidOperationException($"Login failed for Server=sql01;Database=billing;User Id=sync;Password={Password};"));
        context.ServiceConfiguration.Add(services => services.AddSingleton<ILoggerProvider>(state.Logs));
        state.ListenToActivities();
    }

    [When(@"^""([^""]+)"" runs and fails$")]
    public async Task WhenTheJobRunsAndFails(string name)
    {
        await context.EnqueueAsync(name);
        await context.WaitUntilIdleAsync();
        (await context.JobStorage.GetJobAsync(context.LastJobId!.Value))!.State.ShouldBe(JobState.DeadLettered);
    }

    [Then(@"^its span's status and exception event replace the password with ""([^""]+)""$")]
    public void ThenTheSpanIsRedacted(string replacement)
    {
        var span = state.Activities.Single(a => a.GetTagItem("cronlyn.job.id") as string == context.LastJobId.ToString());
        span.StatusDescription.ShouldNotBeNull().ShouldContain($"Password={replacement}");
        var exception = span.Events.Single(e => e.Name == "exception");
        var tags = exception.Tags.ToDictionary(t => t.Key, t => t.Value as string);
        tags["exception.message"].ShouldNotBeNull().ShouldContain($"Password={replacement}");
        tags["exception.stacktrace"].ShouldNotBeNull().ShouldContain($"Password={replacement}");
        string.Concat(tags.Values, span.StatusDescription).ShouldNotContain(Password);
    }

    [Then(@"^Cronlyn's log of the failure replaces the password with ""([^""]+)""$")]
    public void ThenCronlynsLogIsRedacted(string replacement)
    {
        var failures = state.Logs.Entries.Where(e => e.Category.StartsWith("Cronlyn", StringComparison.Ordinal) && e.Exception is not null).ToList();
        failures.ShouldNotBeEmpty();
        failures.ShouldAllBe(e => e.Exception!.Contains($"Password={replacement}") && !e.Exception.Contains(Password) && !e.Message.Contains(Password));
    }

    [Given(@"^each node runs at most (\d+) jobs? at a time$")]
    public void GivenEachNodeRunsAtMost(int workers) => context.CronlynConfiguration.Add(cronlyn => cronlyn.Node.Workers = workers);

    [Given(@"^""([^""]+)"" takes (\d+) seconds to run$")]
    public void GivenTheJobTakes(string name, int seconds)
    {
        context.RegisterJob(name);
        context.Runs.SetBehaviour(name, run => run.BlockOn(Task.Delay(TimeSpan.FromSeconds(seconds), context.Clock)));
    }

    [When(@"^(\d+) executions of ""([^""]+)"" are enqueued at (\d\d:\d\d:\d\d)$")]
    public async Task WhenExecutionsAreEnqueuedAt(int count, string name, string at)
    {
        state.ListenToMetrics();
        await context.EnsureStartedAsync();
        context.Clock.GetUtcNow().TimeOfDay.ShouldBe(TimeSpan.Parse(at, CultureInfo.InvariantCulture));
        _enqueuedAt = context.Clock.GetUtcNow();
        for (var i = 0; i < count; i++)
        {
            await context.EnqueueAsync(name);
        }

        // One worker: each run blocks on the clock for its duration, so move the clock through every run.
        await context.WaitUntilIdleAsync();
        for (var i = 0; i < count; i++)
        {
            var running = context.Runs.Of(name).Where(r => r.IsRunning).ToList();
            if (running.Count == 0)
            {
                break;
            }

            await context.AdvanceAsync(TimeSpan.FromSeconds(3));
            await context.UntilAsync(() => Task.FromResult(running.All(r => !r.IsRunning)), "the run ends");
            await context.WaitUntilIdleAsync();
        }
    }

    [Then(@"^the histogram ""([^""]+)"" records (\d+) and (\d+) seconds for ""([^""]+)""$")]
    public void ThenTheHistogramRecords(string instrument, int first, int second, string name)
    {
        // The meter is process-wide: scenarios running in parallel with a job of the same name add their own measurements. This scenario's
        // runs started exactly 0 and 3 seconds late, and the histogram holds both values.
        context.Runs.Of(name).Select(r => (r.StartedAt - _enqueuedAt).TotalSeconds).Order().ShouldBe([first, second]);
        var values = MeasurementsOf(instrument, name).Select(m => m.Value).ToList();
        values.ShouldContain(first);
        values.ShouldContain(second);
    }

    [Then(@"^each measurement is tagged with the job name and the queue$")]
    public void ThenEachMeasurementIsTagged()
    {
        var ours = state.Measurements.Where(m => m.Instrument == CronlynTelemetry.JobsStartDelay && (string?)m.Tags.GetValueOrDefault(CronlynTelemetry.JobNameTag) == context.RegisteredJobNames.Single()).ToList();
        ours.ShouldNotBeEmpty();
        foreach (var m in ours)
        {
            m.Tags[CronlynTelemetry.QueueNameTag].ShouldBe("default");
        }
    }

    [Given(@"^the queue ""([^""]+)"" is paused$")]
    public async Task GivenTheQueueIsPaused(string queue)
    {
        // Before the nodes start, in the storage they will share, so the scenario can still register its jobs.
        if (context.IsStarted)
        {
            await context.Scheduler.PauseQueueAsync(queue);
        }
        else
        {
            await global::Cronlyn.Engine.QueuePauses.PauseAsync(context.SharedInMemoryStorage, queue, null, "test", context.Clock.GetUtcNow());
        }
    }

    [Given(@"^""([^""]+)"" is enqueued in the queue ""([^""]+)""$")]
    public async Task GivenEnqueuedInTheQueue(string name, string queue)
    {
        await context.EnqueueAsync(name, options: new EnqueueOptions { Queue = queue });
    }

    [Then(@"^the gauge ""([^""]+)"" reports (\d+)(?: seconds)? for ""([^""]+)"" in the queue ""([^""]+)""$")]
    public void ThenTheGaugeReports(string instrument, int value, string name, string queue)
    {
        state.Measurements.Clear();
        _listener ??= state.ListenToMetrics();
        _listener.RecordObservableInstruments();
        var measurement = state.Measurements.Where(m => m.Instrument == instrument
            && (string?)m.Tags.GetValueOrDefault(CronlynTelemetry.JobNameTag) == name
            && (string?)m.Tags.GetValueOrDefault(CronlynTelemetry.QueueNameTag) == queue).ShouldHaveSingleItem();
        measurement.Value.ShouldBe(value);
    }

    [Given(@"^no node was up from (\S+) to (\S+)$")]
    public async Task GivenNoNodeWasUp(string from, string to)
    {
        // A node runs until the downtime, then stops; the step that starts a node moves the clock to the end of the downtime.
        context.SetCurrentTime(CronlynTestContext.ParseTime(from).AddMinutes(-5));
        _listener = state.ListenToMetrics();
        await context.AdvanceToAsync(CronlynTestContext.ParseTime(from));
        await context.StopNodesAsync();
        state.Measurements.Clear();
    }

    [When(@"^a node starts at (\S+)$")]
    public async Task WhenANodeStarts(string at)
    {
        var name = context.RegisteredJobNames.Single();
        context.Runs.SetBehaviour(name, run => run.BlockUntilCancelled());
        context.Clock.SetUtcNow(CronlynTestContext.ParseTime(at));
        await context.RestartAsync();
        await context.Runs.WaitForRunAsync(r => r.JobName == name && r.StartedAt == CronlynTestContext.ParseTime(at));
    }

    [Then(@"^the counter ""([^""]+)"" has counted (\d+) for ""([^""]+)""$")]
    public void ThenTheCounterHasCounted(string instrument, int count, string name)
    {
        // The meter is process-wide and other features run a job of the same name in parallel: the node's start adds its count in one
        // measurement, so look for that one rather than summing everyone's.
        MeasurementsOf(instrument, name).ShouldContain(m => m.Value == count);
    }

    [Then(@"^while its catch-up run executes, the up-down counter ""([^""]+)"" reports (\d+) for ""([^""]+)""$")]
    public void ThenTheUpDownCounterReports(string instrument, int value, string name)
    {
        // This scenario's catch-up run is the only one running, and its start added 1 (other features' runs of the same name add and remove theirs).
        context.Runs.Of(name).Count(r => r.IsRunning).ShouldBe(value);
        MeasurementsOf(instrument, name).ShouldContain(m => m.Value == 1);
    }

    [Given(@"^a request span is current$")]
    public void GivenARequestSpanIsCurrent()
    {
        state.ListenToActivities();
        state.ListenToMetrics();
        _request = new Activity("POST /signup");
        _request.SetParentId(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded);
    }

    [When(@"^""([^""]+)"" is enqueued and runs$")]
    public async Task WhenEnqueuedAndRuns(string name)
    {
        context.EnsureJobRegistered(name);
        await context.EnsureStartedAsync();
        _request!.Start();
        try
        {
            await context.EnqueueAsync(name);
        }
        finally
        {
            _request.Stop(); // restores the previous current activity (none): the idle wait below polls outside the trace
        }

        await context.WaitUntilIdleAsync();
    }

    [Then(@"^the histogram ""([^""]+)"" has measurements tagged ""([^""]+)"" = ""([^""]+)"", ""([^""]+)"" and ""([^""]+)""$")]
    public void ThenTheHistogramHasMeasurementsTagged(string instrument, string tag, string first, string second, string third)
    {
        var operations = state.Measurements.Where(m => m.Instrument == instrument).Select(m => m.Tags.GetValueOrDefault(tag) as string).ToHashSet();
        operations.ShouldContain(first);
        operations.ShouldContain(second);
        operations.ShouldContain(third);
    }

    [Then(@"^the request span has a child span ""([^""]+)""$")]
    public void ThenTheRequestSpanHasAChild(string name)
        => state.Activities.ShouldContain(a => a.OperationName == name && a.ParentSpanId == _request!.SpanId && a.TraceId == _request.TraceId);

    [Then(@"^the job's execution span has a child span ""([^""]+)""$")]
    public void ThenTheJobSpanHasAChild(string name)
    {
        var job = state.Activities.Where(a => a.GetTagItem("cronlyn.job.id") as string == context.LastJobId.ToString() && !a.OperationName.StartsWith("cronlyn.storage.", StringComparison.Ordinal)).ShouldHaveSingleItem();
        state.Activities.ShouldContain(a => a.OperationName == name && a.ParentSpanId == job.SpanId);
    }

    [Then(@"^the polling loop, which runs outside any trace, starts no span$")]
    public void ThenThePollingLoopStartsNoSpan()
    {
        // Claims and polls ran with no current activity: no storage span is a trace root, and none of this scenario's traces holds a claim.
        state.Activities.Where(a => a.OperationName.StartsWith("cronlyn.storage.", StringComparison.Ordinal)).ShouldAllBe(a => a.ParentSpanId != default);
        var job = state.Activities.Single(a => a.GetTagItem("cronlyn.job.id") as string == context.LastJobId.ToString() && !a.OperationName.StartsWith("cronlyn.storage.", StringComparison.Ordinal));
        state.Activities.Where(a => a.OperationName == "cronlyn.storage.acquire_batch" && (a.TraceId == _request!.TraceId || a.TraceId == job.TraceId)).ShouldBeEmpty();
    }

    private Activity? _request;
    private DateTimeOffset _enqueuedAt;
    private System.Diagnostics.Metrics.MeterListener? _listener;

    private IEnumerable<(string Instrument, Dictionary<string, object?> Tags, double Value)> MeasurementsOf(string instrument, string jobName)
        => state.Measurements.Where(m => m.Instrument == instrument && (string?)m.Tags.GetValueOrDefault(CronlynTelemetry.JobNameTag) == jobName);

    private IEnumerable<(string Instrument, Dictionary<string, object?> Tags, double Value)> OurMeasurements()
        => state.Measurements.Where(m => m.Tags.TryGetValue(CronlynTelemetry.JobNameTag, out var name) && MetricJobs.Contains(name as string));
}
