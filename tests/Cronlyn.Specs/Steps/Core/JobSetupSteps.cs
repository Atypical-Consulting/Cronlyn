using System.Text.Json;
using System.Text.Json.Nodes;
using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Specs.Steps.Core;

/// <summary>CORE: JobChaining.feature (v1 scenarios) and JobDefinitionAndRegistration.feature (DI scopes, payload versioning).</summary>
[Binding]
public sealed class JobSetupSteps(CronlynTestContext context)
{
    private const string VersionedJob = "versioned-job";

    // ------------------------------------------------------------ chains

    [Given(@"^a chain ""([^""]+)"" then ""([^""]+)""$")]
    public async Task GivenAChain(string parent, string child)
    {
        context.CronlynConfiguration.Add(c => c
            .AddJob<ParentTestJob, JsonObject?, JsonObject?>(parent)
            .AddJob<ChildTestJob, JsonObject?>(child));
        await context.EnsureStartedAsync();
        context.LastJobId = await context.Scheduler.Chain()
            .Then<ParentTestJob>(new JsonObject { ["catalog"] = "eu" })
            .Then<ChildTestJob>()
            .EnqueueAsync();
    }

    [When(@"^""([^""]+)"" succeeds$")]
    public async Task WhenSucceeds(string name)
    {
        await context.WaitUntilIdleAsync();
        Assert.Equal(JobState.Succeeded, (await context.FindLatestJobAsync(name))?.State);
    }

    [Then(@"^""([^""]+)"" is enqueued with the output of ""([^""]+)"" as its payload$")]
    public async Task ThenEnqueuedWithTheOutput(string child, string parent)
    {
        var output = JsonNode.Parse((await context.FindLatestJobAsync(parent))!.Result!);
        var childJob = await context.FindLatestJobAsync(child) ?? throw new InvalidOperationException($"'{child}' was not enqueued.");
        Assert.True(JsonNode.DeepEquals(output, JsonNode.Parse(childJob.Payload!)));
        Assert.True(JsonNode.DeepEquals(output, Assert.Single(context.Runs.Of(child)).Payload));
    }

    /// <summary>The middle step fails on every attempt from the start, so it exists (and is retrying) when the shared "is dead-lettered" step runs.</summary>
    [Given(@"^a chain ""([^""]+)"" then ""([^""]+)"" with compensation ""([^""]+)""$")]
    public async Task GivenAChainWithCompensation(string first, string second, string compensation)
    {
        context.CronlynConfiguration.Add(c => c
            .AddJob<ParentTestJob, JsonObject?, JsonObject?>(first)
            .AddJob<ChildTestJob, JsonObject?>(second, job => job.Retry = RetryPolicy.Exponential(3, TimeSpan.FromSeconds(1)))
            .AddJob<CompensationTestJob, JsonObject?>(compensation));
        context.Runs.Throw(second, () => new InvalidOperationException($"Simulated failure of '{second}'."));
        await context.EnsureStartedAsync();
        context.LastJobId = await context.Scheduler.Chain()
            .Then<ParentTestJob>(new JsonObject { ["orderId"] = 981 })
            .Then<ChildTestJob>()
            .CompensateWith<CompensationTestJob>()
            .EnqueueAsync();
        await context.WaitUntilIdleAsync();
    }

    [Then(@"^""([^""]+)"" is enqueued$")]
    public async Task ThenIsEnqueued(string name)
    {
        await context.WaitUntilIdleAsync();
        var jobs = (await context.JobStorage.QueryJobsAsync(new JobQuery { JobName = name })).Items;
        var compensation = Assert.Single(jobs);

        // Only once the failing step was dead-lettered, not when it first failed.
        var failed = await context.JobStorage.QueryJobsAsync(new JobQuery { States = [JobState.DeadLettered] });
        var deadLettered = Assert.Single(failed.Items);
        Assert.True(compensation.CreatedAt >= deadLettered.FinishedAt, $"'{name}' was created at {compensation.CreatedAt:O}, before the step was dead-lettered at {deadLettered.FinishedAt:O}.");
    }

    // ------------------------------------------------------------ dependency injection

    [Given(@"^""([^""]+)"" requires an IEmailSender in its constructor$")]
    public void GivenRequiresAnEmailSender(string name)
    {
        context.CronlynConfiguration.Add(c => c.AddJob<EmailTestJob, JsonObject?>(name));
        context.ServiceConfiguration.Add(s => s.AddSingleton<EmailSenderLog>());
    }

    [Given(@"^IEmailSender is registered as scoped$")]
    public void GivenIEmailSenderIsScoped() => context.ServiceConfiguration.Add(s => s.AddScoped<IEmailSender, FakeEmailSender>());

    [When(@"^""([^""]+)"" runs twice$")]
    public async Task WhenRunsTwice(string name)
    {
        await context.EnsureStartedAsync();
        for (var i = 0; i < 2; i++)
        {
            context.LastJobId = await context.Scheduler.EnqueueAsync(name);
            await context.WaitUntilIdleAsync();
        }
    }

    [Then(@"^each execution receives its own IEmailSender instance$")]
    public void ThenEachExecutionReceivesItsOwnInstance()
    {
        var used = EmailLog().Used.ToList();
        Assert.Equal(2, used.Count);
        Assert.NotSame(used[0], used[1]);
    }

    [Then(@"^each instance is disposed when its execution ends$")]
    public void ThenEachInstanceIsDisposed()
    {
        // The host is still running: only the end of each execution's scope can have disposed them.
        var used = EmailLog().Used.ToList();
        Assert.Equal(2, used.Count);
        Assert.All(used, sender => Assert.True(sender.Disposed));
    }

    // ------------------------------------------------------------ payload versioning

    [Given(@"^a stored job with payload schema version (\d+)$")]
    public async Task GivenAStoredJob(int version)
    {
        context.RegisterJob(VersionedJob);
        var now = context.Clock.GetUtcNow();
        var id = JobId.New(context.Clock);
        await context.SharedInMemoryStorage.EnqueueAsync(new NewJob
        {
            Id = id,
            JobName = VersionedJob,
            State = JobState.Enqueued,
            Payload = """{"userId":42}""",
            PayloadVersion = version,
            CreatedAt = now,
            DueAt = now,
        });
        context.LastJobId = id;
    }

    [Given(@"^the job class now expects payload schema version (\d+)$")]
    public void GivenTheJobExpectsVersion(int version) => context.RegisterJob(VersionedJob, job => job.PayloadVersion = version);

    [Given(@"^a migration from version (\d+) to (\d+) is registered$")]
    public void GivenAMigration(int from, int to) => context.RegisterJob(VersionedJob, job => job.MigratePayload(from, to, payload =>
    {
        payload["locale"] = "en";
        return payload;
    }));

    [Given(@"^the job class expects version (\d+) with no migration from version (\d+)$")]
    public void GivenNoMigrationPath(int version, int from) => context.RegisterJob(VersionedJob, job =>
    {
        job.PayloadVersion = version;
        job.MigratePayload(from + 1, version, payload => payload); // a later step exists, the first one does not
    });

    [Then(@"^the payload is migrated before execution$")]
    public void ThenThePayloadIsMigrated() => Assert.Equal("en", (string?)Assert.Single(context.Runs.Of(VersionedJob)).Payload!["locale"]);

    [Then(@"^the execution uses the version (\d+) payload$")]
    public void ThenTheExecutionUsesTheVersion2Payload(int version)
    {
        Assert.Equal(2, version);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"userId":42,"locale":"en"}"""), context.Runs.Of(VersionedJob).Single().Payload));
    }

    [Then(@"^the attempt is recorded with code ""([^""]+)""$")]
    public async Task ThenTheAttemptIsRecordedWithCode(string code)
    {
        var attempt = Assert.Single(await context.JobStorage.GetAttemptsAsync(context.LastJobId!.Value));
        Assert.Equal(code, attempt.ErrorCode);
        Assert.Equal(typeof(CronlynException).FullName, attempt.ExceptionType);
    }

    [Then(@"^the job is not retried$")]
    public async Task ThenTheJobIsNotRetried()
    {
        await context.RunPendingAsync();
        Assert.Single(await context.JobStorage.GetAttemptsAsync(context.LastJobId!.Value));
        Assert.Empty(context.Runs.Of(VersionedJob));
    }

    private EmailSenderLog EmailLog() => context.FirstNode.Host.Services.GetRequiredService<EmailSenderLog>();
}
