using System.Text.Json.Nodes;
using Cronlyn.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Specs.Steps.Storage;

/// <summary>EnqueueWithSaveChanges.feature: jobs added to the application's DbContext, stored by its own SaveChanges.</summary>
[Binding]
[Scope(Feature = "Enqueue with SaveChanges")]
public sealed class EnqueueWithSaveChangesSteps(CronlynTestContext context)
{
    private const string Job = "send-order-confirmation";

    private AsyncServiceScope _scope; // the current request: one DbContext, replaced after each SaveChanges
    private CronlynException? _refusal;

    private CronlynTestDbContext Db => _scope.ServiceProvider.GetRequiredService<CronlynTestDbContext>();

    [AfterScenario(Order = 100)]
    public ValueTask DisposeScopeAsync() => _scope.DisposeAsync();

    [Given(@"^an application that stores jobs in ""([^""]+)"" through its DbContext$")]
    public async Task GivenAnApplicationWithItsDbContext(string provider)
    {
        await StorageSteps.UseProviderAsync(context, provider);
        await StartAsync();
    }

    [Given("^an application that stores jobs in memory$")]
    public Task GivenAnApplicationInMemory() => StartAsync();

    private async Task StartAsync()
    {
        context.EnsureJobRegistered(Job);
        await context.EnsureStartedAsync();
        _scope = context.FirstNode.Host.Services.CreateAsyncScope();
    }

    [Given(@"^the order ""([^""]+)"" is stored, and order numbers are unique$")]
    public async Task GivenTheOrderIsStored(string number)
    {
        Db.Orders.Add(new TestOrder { Number = number });
        await Db.SaveChangesAsync();
        await NextRequestAsync();
    }

    [When(@"^(?:the|another) order ""([^""]+)"" and the job ""send-order-confirmation"" are added to the DbContext$")]
    public async Task WhenAnOrderAndTheJobAreAdded(string number)
    {
        Db.Orders.Add(new TestOrder { Number = number });
        await AddAsync(new JsonObject { ["order"] = number });
    }

    [When(@"^the job ""send-order-confirmation"" is added to the DbContext$")]
    public Task WhenTheJobIsAdded() => TryAddAsync(null);

    [When(@"^the job ""send-order-confirmation"" is added to the DbContext with (an idempotency key|a tenant)$")]
    public Task WhenTheJobIsAddedWith(string option)
        => TryAddAsync(option == "a tenant" ? new EnqueueOptions { Tenant = "acme" } : new EnqueueOptions { IdempotencyKey = "order-1" });

    [When(@"^the job ""send-order-confirmation"" is added to the DbContext on the queue ""([^""]+)"" with the tag ""([^""]+)"" = ""([^""]+)""$")]
    public Task WhenTheJobIsAddedOnAQueueWithATag(string queue, string key, string value)
        => AddAsync([], new EnqueueOptions { Queue = queue, Tags = new Dictionary<string, string> { [key] = value } });

    [When("^SaveChanges is called$")]
    public async Task WhenSaveChangesIsCalled()
    {
        await Db.SaveChangesAsync();
        await NextRequestAsync();
    }

    [When("^SaveChanges is called and fails$")]
    public async Task WhenSaveChangesFails()
    {
        await Should.ThrowAsync<DbUpdateException>(Db.SaveChangesAsync());
        await NextRequestAsync();
    }

    [Then(@"^the storage holds (\d+) orders? and (\d+) jobs?$")]
    public async Task ThenTheStorageHolds(int orders, int jobs)
    {
        await using var scope = context.FirstNode.Host.Services.CreateAsyncScope(); // another DbContext: what is stored, not what is tracked
        (await scope.ServiceProvider.GetRequiredService<CronlynTestDbContext>().Orders.CountAsync()).ShouldBe(orders);
        (await scope.ServiceProvider.GetRequiredService<IJobStorage>().CountJobsAsync(new JobQuery())).ShouldBe(jobs);
    }

    [Then(@"^""send-order-confirmation"" runs once, with the payload it was added with$")]
    public async Task ThenTheJobRunsOnce()
    {
        await context.WaitUntilIdleAsync();
        var run = context.Runs.Of(Job).ShouldHaveSingleItem();
        run.JobId.ShouldBe(context.LastJobId!.Value);
        run.Payload!.ToJsonString().ShouldBe("""{"order":"A-1"}""");
        (await context.JobStorage.GetJobAsync(run.JobId))!.State.ShouldBe(JobState.Succeeded);
    }

    [Then(@"^the stored job is ""Enqueued"" on the queue ""([^""]+)"" and is found by the tag ""([^""]+)"" = ""([^""]+)""$")]
    public async Task ThenTheStoredJobIs(string queue, string key, string value)
    {
        var page = await context.JobStorage.QueryJobsAsync(new JobQuery { Tags = new Dictionary<string, string> { [key] = value } });
        var job = page.Items.ShouldHaveSingleItem();
        (job.Id, job.State, job.Queue, job.Tags[key]).ShouldBe((context.LastJobId!.Value, JobState.Enqueued, queue, value)); // no node claims that queue
    }

    [Then(@"^the call is refused with the error code ""([^""]+)"", which names ""([^""]+)""$")]
    public void ThenTheCallIsRefused(string code, string name)
    {
        _refusal.ShouldNotBeNull().Code.ShouldBe(code);
        (_refusal.Message + " " + _refusal.Fix).ShouldContain(name, Case.Sensitive);
    }

    private async Task TryAddAsync(EnqueueOptions? options) => _refusal = await Should.ThrowAsync<CronlynException>(AddAsync([], options));

    private async Task AddAsync(JsonObject payload, EnqueueOptions? options = null)
        => context.LastJobId = await _scope.ServiceProvider.GetRequiredService<IJobScheduler>().AddToDbContextAsync<TestJob>(payload, options);

    private async Task NextRequestAsync()
    {
        await _scope.DisposeAsync();
        _scope = context.FirstNode.Host.Services.CreateAsyncScope();
    }
}
