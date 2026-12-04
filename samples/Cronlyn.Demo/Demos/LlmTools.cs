using Cronlyn.AI;
using Microsoft.Extensions.AI;

namespace Cronlyn.Demo.Demos;

// Shows: a job as a tool for an LLM. "generate-report" is registered with AllowAsTool. "ask-assistant" hands it to the model as an
// AIFunction (jobs.AsAIFunction<GenerateReport>()) through a chat client with function invocation. The model calls the tool, which
// enqueues generate-report and returns its job id; the model's answer quotes it.
// Visible: ask-assistant's logs (the model's answer with the job id) and the generate-report execution it created.

public sealed record ReportRequest(string Region, string Month);

[CronlynJob("generate-report")]
public sealed class GenerateReport(ILogger<GenerateReport> logger) : IJob<ReportRequest>
{
    public async Task ExecuteAsync(ReportRequest payload, JobContext context, CancellationToken cancellationToken)
    {
        await Task.Delay(1000, cancellationToken);
        logger.LogInformation("Monthly sales report for {Region}, {Month}, generated", payload.Region, payload.Month);
    }
}

[CronlynJob("ask-assistant")]
public sealed class AskAssistant([FromKeyedServices("primary")] IChatClient chat, IJobScheduler jobs, ILogger<AskAssistant> logger) : IJob
{
    public async Task ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        using var client = chat.AsBuilder().UseFunctionInvocation().Build();
        var response = await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "Please prepare last month's sales report for the EU region (2026-11).")],
            new ChatOptions { Tools = [jobs.AsAIFunction<GenerateReport>()] },
            cancellationToken);
        logger.LogInformation("Assistant: {Answer}", response.Text);
    }
}

public sealed class LlmToolsDemo : IDemo
{
    public DemoInfo Info { get; } = new(
        "Jobs as tools for an LLM",
        "generate-report is registered with AllowAsTool(...). ask-assistant gives jobs.AsAIFunction<GenerateReport>() to the model; the model calls it, which enqueues the report and returns its job id.",
        "The logs of ask-assistant quote the job id; that generate-report execution follows.",
        "ask-assistant", "generate-report");

    public void Register(CronlynBuilder cronlyn)
    {
        cronlyn.AddGenerateReportJob(job => job.AllowAsTool("Generates the monthly sales report for a region"));
        cronlyn.AddAskAssistantJob(job => job.Queue = "ai");
    }

    public async Task RunAsync(DemoRound round, CancellationToken cancellationToken)
        => await round.Jobs.EnqueueAsync<AskAssistant>(cancellationToken: cancellationToken);
}
