using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Specs.Steps.Core;

/// <summary>CORE: JobChaining.feature (v1 scenarios) and JobDefinitionAndRegistration.feature (DI scopes, payload versioning).</summary>
[Binding]
public sealed class JobSetupSteps(CronlynTestContext context)
{
    private const string VersionedJob = "versioned-job";

    /// <summary>The payload migrations the engine applied, in order (from, to).</summary>
    private readonly ConcurrentQueue<(int From, int To)> _migrations = new();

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
        ((await context.FindLatestJobAsync(name))?.State).ShouldBe(JobState.Succeeded);
    }

    [Then(@"^""([^""]+)"" is enqueued with the output of ""([^""]+)"" as its payload$")]
    public async Task ThenEnqueuedWithTheOutput(string child, string parent)
    {
        var output = JsonNode.Parse((await context.FindLatestJobAsync(parent))!.Result!);
        var childJob = await context.FindLatestJobAsync(child) ?? throw new InvalidOperationException($"'{child}' was not enqueued.");
        JsonNode.DeepEquals(output, JsonNode.Parse(childJob.Payload!)).ShouldBeTrue($"The child payload {childJob.Payload} is not the parent output {output?.ToJsonString()}.");
        JsonNode.DeepEquals(output, context.Runs.Of(child).ShouldHaveSingleItem().Payload).ShouldBeTrue();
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
        var compensation = jobs.ShouldHaveSingleItem();

        // Only once the failing step was dead-lettered, not when it first failed.
        var failed = await context.JobStorage.QueryJobsAsync(new JobQuery { States = [JobState.DeadLettered] });
        var deadLettered = failed.Items.ShouldHaveSingleItem();
        compensation.CreatedAt.ShouldBeGreaterThanOrEqualTo(deadLettered.FinishedAt.ShouldNotBeNull(), $"'{name}' was created at {compensation.CreatedAt:O}, before the step was dead-lettered at {deadLettered.FinishedAt:O}.");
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
        used.Count.ShouldBe(2);
        used[1].ShouldNotBeSameAs(used[0]);
    }

    [Then(@"^each instance is disposed when its execution ends$")]
    public void ThenEachInstanceIsDisposed()
    {
        // The host is still running: only the end of each execution's scope can have disposed them.
        var used = EmailLog().Used.ToList();
        used.Count.ShouldBe(2);
        foreach (var sender in used)
        {
            sender.Disposed.ShouldBeTrue();
        }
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
        _migrations.Enqueue((from, to));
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
    public void ThenThePayloadIsMigrated() => ((string?)context.Runs.Of(VersionedJob).ShouldHaveSingleItem().Payload!["locale"]).ShouldBe("en");

    [Then(@"^the execution uses the version (\d+) payload$")]
    public void ThenTheExecutionUsesTheVersionPayload(int version)
    {
        _migrations.Last().To.ShouldBe(version);
        JsonNode.DeepEquals(JsonNode.Parse("""{"userId":42,"locale":"en"}"""), context.Runs.Of(VersionedJob).Single().Payload).ShouldBeTrue();
    }

    [Then(@"^only the migration from version (\d+) to (\d+) is applied$")]
    public void ThenOnlyTheMigrationIsApplied(int from, int to) => _migrations.ShouldBe([(from, to)]);

    [Then(@"^the attempt is recorded with code ""([^""]+)""$")]
    public async Task ThenTheAttemptIsRecordedWithCode(string code)
    {
        var attempt = (await context.JobStorage.GetAttemptsAsync(context.LastJobId!.Value)).ShouldHaveSingleItem();
        attempt.ErrorCode.ShouldBe(code);
        attempt.ExceptionType.ShouldBe(typeof(CronlynException).FullName);
    }

    [Then(@"^the job is not retried$")]
    public async Task ThenTheJobIsNotRetried()
    {
        await context.RunPendingAsync();
        (await context.JobStorage.GetAttemptsAsync(context.LastJobId!.Value)).ShouldHaveSingleItem();
        context.Runs.Of(VersionedJob).ShouldBeEmpty();
    }

    // ------------------------------------------------------------ job context across attempts

    [Given(@"^""([^""]+)"" records the JobId and Attempt of its JobContext on each attempt$")]
    public void GivenRecordsTheJobContext(string name)
        => context.RegisterJob(name, job => job.Retry = RetryPolicy.Exponential(3, TimeSpan.FromSeconds(1)));

    [Given(@"^""([^""]+)"" throws on its first (\d+) attempts and succeeds on its third$")]
    public void GivenThrowsOnItsFirstAttempts(string name, int failures)
        => context.Runs.SetBehaviour(name, run => run.Attempt <= failures ? Task.FromException(new HttpRequestException("transient")) : Task.CompletedTask);

    [When(@"^""([^""]+)"" is enqueued and every retry is due$")]
    public async Task WhenEnqueuedAndEveryRetryIsDue(string name)
    {
        await context.EnsureStartedAsync();
        context.LastJobId = await context.Scheduler.EnqueueAsync(name);
        await context.RunPendingAsync();
    }

    [Then(@"^""([^""]+)"" recorded the attempts 1, 2 and 3$")]
    public void ThenRecordedTheAttempts(string name)
        => context.Runs.Of(name).Select(r => r.Attempt).Order().ShouldBe([1, 2, 3]);

    [Then(@"^the (\d+) recorded job ids are the id that EnqueueAsync returned$")]
    public void ThenTheRecordedJobIds(int count)
    {
        var ids = context.Runs.All.Select(r => r.JobId).ToList();
        ids.Count.ShouldBe(count);
        ids.ShouldAllBe(id => id == context.LastJobId!.Value);
    }

    private EmailSenderLog EmailLog() => context.FirstNode.Host.Services.GetRequiredService<EmailSenderLog>();
}
