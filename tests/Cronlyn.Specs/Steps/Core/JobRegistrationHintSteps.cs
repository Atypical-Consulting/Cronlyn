namespace Cronlyn.Specs.Steps.Core;

/// <summary>CORE: JobRegistrationHints.feature. Calls the public scheduler API and reads the exception.</summary>
[Binding]
public sealed class JobRegistrationHintSteps(CronlynTestContext context)
{
    private Func<Task>? _call;
    private Exception? _thrown;

    [Given(@"^a job class ""([^""]+)"" that is not registered$")]
    public void GivenNotRegistered(string className)
        => _call = () => className switch
        {
            "PipelineJob" => context.Scheduler.EnqueueAsync<HintJobs.PipelineJob>(),
            "Job" => context.Scheduler.EnqueueAsync<HintJobs.Job>(),
            "SendWelcomeEmail" => context.Scheduler.EnqueueAsync<HintJobs.SendWelcomeEmail>(),
            _ => throw new InvalidOperationException($"No fixture job class '{className}'."),
        };

    [Given(@"^a job class ""PipelineJob"" registered without AllowAsTool$")]
    public void GivenRegisteredWithoutTool()
    {
        context.CronlynConfiguration.Add(cronlyn => cronlyn.AddJob<HintJobs.PipelineJob>("pipeline"));
        _call = () =>
        {
            context.Scheduler.AsAIFunction<HintJobs.PipelineJob>();
            return Task.CompletedTask;
        };
    }

    [When(@"^the job is enqueued$")]
    public async Task WhenEnqueued()
    {
        await context.EnsureStartedAsync();
        await Run();
    }

    [When(@"^a chain with that job as its step is enqueued$")]
    public async Task WhenChainEnqueued()
    {
        await context.EnsureStartedAsync();
        _call = () => context.Scheduler.Chain().Then<HintJobs.PipelineJob>().EnqueueAsync();
        await Run();
    }

    [When(@"^the job is exposed as an AI function$")]
    public async Task WhenExposed()
    {
        await context.EnsureStartedAsync();
        await Run();
    }

    [Then(@"^the call fails with ""(.+)""$")]
    public void ThenFails(string message) => _thrown.ShouldNotBeNull().Message.ShouldBe(message);

    [Then(@"^the fix reads ""(.+)""$")]
    public void ThenFixReads(string fix)
        => _thrown.ShouldBeOfType<CronlynException>().Fix.ShouldBe(fix.Replace("\\\"", "\"", StringComparison.Ordinal));

    private async Task Run()
    {
        try
        {
            await _call!();
        }
        catch (Exception exception)
        {
            _thrown = exception;
        }
    }
}

/// <summary>Job classes named for the registration hints; none of them is ever registered by the generator.</summary>
internal static class HintJobs
{
    public sealed class PipelineJob : IJob
    {
        public Task ExecuteAsync(JobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    public sealed class Job : IJob
    {
        public Task ExecuteAsync(JobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    public sealed class SendWelcomeEmail : IJob
    {
        public Task ExecuteAsync(JobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
