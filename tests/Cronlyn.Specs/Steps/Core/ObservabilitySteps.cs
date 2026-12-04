using System.Diagnostics;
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

    private IEnumerable<(string Instrument, Dictionary<string, object?> Tags)> OurMeasurements()
        => state.Measurements.Where(m => m.Tags.TryGetValue(CronlynTelemetry.JobNameTag, out var name) && MetricJobs.Contains(name as string));
}
