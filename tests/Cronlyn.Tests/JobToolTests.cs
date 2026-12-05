using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Tests;

/// <summary>docs/llm-jobs.md "Jobs as LLM tools".</summary>
public class JobToolTests
{
    [Fact]
    public async Task A_job_without_a_payload_is_a_tool_that_takes_an_empty_object()
    {
        await using var host = await TestHost.StartAsync(cronlyn => cronlyn.AddHourlyJob(job => job.AllowAsTool("Runs the hourly sync")).AddPingJob());

        var tool = host.Jobs.AsAIFunction<Hourly>();
        (tool.Name, tool.Description).ShouldBe(("hourly", "Runs the hourly sync"));
        JsonSerializer.Serialize(tool.JsonSchema).ShouldBe("""{"type":"object","properties":{}}""");

        var error = Should.Throw<CronlynException>(() => host.Jobs.AsAIFunction<Payloads.Ping>());
        error.Code.ShouldBe(CronlynErrorCodes.LlmToolNotAllowed);
    }
}
