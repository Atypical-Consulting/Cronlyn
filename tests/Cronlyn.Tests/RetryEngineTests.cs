using Cronlyn.Engine;
using Cronlyn.Tests.Payloads;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cronlyn.Tests;

/// <summary>docs/execution.md "Retries": attempt counting and backoff, through the engine.</summary>
public class RetryEngineTests
{
    [Theory]
    [InlineData(0, JobState.Succeeded, 1)]
    [InlineData(2, JobState.Succeeded, 3)]
    [InlineData(3, JobState.DeadLettered, 3)]
    [InlineData(7, JobState.DeadLettered, 3)]
    public async Task A_failing_job_gets_exactly_its_attempts_then_is_dead_lettered(int failures, JobState state, int attempts)
    {
        await using var host = await TestHost.StartAsync(cronlyn => cronlyn.AddFlakyJob(job => job.Retry = RetryPolicy.Exponential(3, TimeSpan.FromSeconds(10))));
        var id = await host.Jobs.EnqueueAsync<Flaky>(new Ticket("x", level: failures));
        await host.RunUntilDoneAsync();

        var job = (await host.Storage.GetJobAsync(id))!;
        var history = await host.Storage.GetAttemptsAsync(id);
        (job.State, job.Attempt).ShouldBe((state, attempts));
        history.Select(a => (a.Number, a.Outcome)).ShouldBe(Enumerable.Range(1, attempts)
            .Select(n => (n, (AttemptOutcome?)(n <= failures ? AttemptOutcome.Failed : AttemptOutcome.Succeeded))));
    }

    [Fact]
    public async Task Without_jitter_the_backoff_doubles_from_the_initial_delay()
    {
        await using var host = await TestHost.StartAsync(cronlyn => cronlyn.AddFlakyJob(job => job.Retry = RetryPolicy.Exponential(4, TimeSpan.FromSeconds(10))));
        var id = await host.Jobs.EnqueueAsync<Flaky>(new Ticket("x", level: 9));
        await host.RunUntilDoneAsync();

        var history = await host.Storage.GetAttemptsAsync(id);
        history.Zip(history.Skip(1)).Select(p => p.Second.StartedAt - p.First.FinishedAt!.Value)
            .ShouldBe([TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(40)]);
    }

    [Fact]
    public async Task A_non_retryable_exception_dead_letters_at_once_and_a_replay_starts_a_new_budget()
    {
        await using var host = await TestHost.StartAsync(cronlyn => cronlyn.AddFlakyJob(job => job.Retry = RetryPolicy.Exponential(3, TimeSpan.FromSeconds(1)).DoNotRetry<ArgumentException>()));
        var id = await host.Jobs.EnqueueAsync<Flaky>(new Ticket("arg", level: 100));
        await host.RunUntilDoneAsync();
        ((await host.Storage.GetJobAsync(id))!.State).ShouldBe(JobState.DeadLettered);
        (await host.Storage.GetAttemptsAsync(id)).ShouldHaveSingleItem();

        var retried = await host.Jobs.EnqueueAsync<Flaky>(new Ticket("x", level: 100));
        await host.RunUntilDoneAsync();
        ((await host.Storage.GetAttemptsAsync(retried)).Count).ShouldBe(3);

        await host.Jobs.RetryAsync(retried);
        await host.RunUntilDoneAsync();
        var history = await host.Storage.GetAttemptsAsync(retried);
        history.Count.ShouldBe(6);
        ((await host.Storage.GetJobAsync(retried))!.State).ShouldBe(JobState.DeadLettered);
    }

    [Fact]
    public async Task The_provider_is_not_asked_about_a_failure_the_engine_never_retries()
    {
        var provider = new CountingRetryPolicyProvider();
        await using var host = await TestHost.StartAsync(
            cronlyn => cronlyn.AddVersionedJob(job => job.PayloadVersion = 3).AddRetryPolicyProvider<CountingRetryPolicyProvider>(),
            services => services.AddSingleton(provider));
        var id = JobId.New(host.Clock);
        await host.Storage.EnqueueAsync(new Cronlyn.Storage.NewJob
        {
            Id = id, JobName = "versioned", State = JobState.Enqueued, Payload = """{"path":[]}""", PayloadVersion = 1,
            CreatedAt = host.Clock.GetUtcNow(), DueAt = host.Clock.GetUtcNow(),
        });
        await host.RunUntilDoneAsync();

        var job = (await host.Storage.GetJobAsync(id))!;
        (job.State, job.ErrorCode, job.Attempt).ShouldBe((JobState.DeadLettered, CronlynErrorCodes.PayloadNoMigration, 1));
        provider.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task A_result_delivery_keeps_the_job_s_list_of_delays_and_is_never_passed_to_the_provider()
    {
        var provider = new CountingRetryPolicyProvider();
        await using var services = new ServiceCollection()
            .AddSingleton(provider)
            .AddCronlyn(cronlyn => cronlyn.UseInMemory().AddRetryPolicyProvider<CountingRetryPolicyProvider>().AddVersionedJob(job =>
            {
                job.Retry = RetryPolicy.Intervals(4, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5)).DoNotRetry<TimeoutException>();
                job.SendResultTo("orders", "api/orders");
            }))
            .BuildServiceProvider();
        var delivery = services.GetRequiredService<JobRegistry>().Find(ResultDelivery.JobName("versioned"))!;
        delivery.Options.Retry.Attempts.ShouldBe(4);
        delivery.Options.Retry.Delays.ShouldBe([TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5)]);
        (delivery.Options.Retry.ShouldRetry(new TimeoutException())).ShouldBeTrue();

        var policy = await RetryPolicies.ResolveAsync(
            services.GetRequiredService<IServiceScopeFactory>(), delivery, null, 1, new TimeoutException(), NullLogger.Instance, CancellationToken.None);
        policy.ShouldBeSameAs(delivery.Options.Retry);
        provider.Calls.ShouldBe(0);
    }

    private sealed class CountingRetryPolicyProvider : IRetryPolicyProvider
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public ValueTask<RetryPolicy?> GetPolicyAsync(RetryPolicyContext context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            return ValueTask.FromResult<RetryPolicy?>(RetryPolicy.Intervals(9, TimeSpan.FromSeconds(1)));
        }
    }
}
