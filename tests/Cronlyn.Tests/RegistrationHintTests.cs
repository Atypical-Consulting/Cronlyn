namespace Cronlyn.Tests;

/// <summary>The not-registered hint names the method the generator emits (docs/jobs.md).</summary>
public class RegistrationHintTests
{
    private sealed class PipelineJob : IJob
    {
        public Task ExecuteAsync(JobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class Job : IJob
    {
        public Task ExecuteAsync(JobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Fact]
    public async Task Registry_Get_counts_a_trailing_Job_once_and_keeps_a_class_named_Job()
    {
        await using var host = await TestHost.StartAsync(_ => { });
        var registry = ((Engine.JobScheduler)host.Jobs).Registry;

        Should.Throw<InvalidOperationException>(() => registry.Get<PipelineJob>()).Message
            .ShouldBe("PipelineJob is not registered. Call cronlyn.AddPipelineJob().");
        Should.Throw<InvalidOperationException>(() => registry.Get<Job>()).Message
            .ShouldBe("Job is not registered. Call cronlyn.AddJobJob().");
    }
}
