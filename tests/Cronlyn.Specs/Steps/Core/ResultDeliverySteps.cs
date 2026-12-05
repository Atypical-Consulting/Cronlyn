using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Cronlyn.Specs.Steps.Core;

/// <summary>Scenario state of ResultDelivery.feature (Reqnroll creates one per scenario; the nodes get it as a singleton).</summary>
public sealed class ResultDeliveryState
{
    /// <summary>The fake endpoint behind each named HTTP client, by client name.</summary>
    internal Dictionary<string, FakeHttpEndpoint> Endpoints { get; } = [];

    /// <summary>What each <see cref="ResultTestJob"/> returns, by job name.</summary>
    internal ConcurrentDictionary<string, JsonNode?> Results { get; } = new();
}

/// <summary>A job that runs like <see cref="TestJob"/> (recorded, throws on demand) and returns the result its scenario set for its name.</summary>
public sealed class ResultTestJob(ResultDeliveryState state, TestJobRegistry registry, TestNodeInfo node, TimeProvider time) : IJob<JsonObject?, JsonNode?>
{
    public async Task<JsonNode?> ExecuteAsync(JsonObject? payload, JobContext context, CancellationToken cancellationToken)
    {
        await new TestJob(registry, node, time).ExecuteAsync(payload, context, cancellationToken);
        return state.Results.TryGetValue(context.JobName, out var result) ? result?.DeepClone() : null;
    }
}

/// <summary>ResultDelivery.feature: a job's result posted through a named HTTP client to a fake endpoint.</summary>
[Binding]
[Scope(Feature = "Result delivery")]
public sealed class ResultDeliverySteps(CronlynTestContext context, ResultDeliveryState state)
{
    [Given(@"^a named HTTP client ""([^""]+)"" with the base address ""([^""]+)""((?: and a fake endpoint)?)$")]
    public void GivenANamedHttpClient(string name, string baseAddress, string suffix)
    {
        _ = suffix; // every client gets a fake endpoint, so no request ever leaves the process
        var endpoint = new FakeHttpEndpoint(() => context.Clock);
        state.Endpoints[name] = endpoint;
        context.ServiceConfiguration.Add(services =>
        {
            services.TryAddSingleton(state);
            services.AddHttpClient(name, client => client.BaseAddress = new Uri(baseAddress))
                .ConfigurePrimaryHttpMessageHandler(() => endpoint);
        });
    }

    [Given(@"^a named HTTP client ""([^""]+)"" with no base address$")]
    public void GivenANamedHttpClientWithNoBaseAddress(string name)
    {
        var endpoint = new FakeHttpEndpoint(() => context.Clock);
        state.Endpoints[name] = endpoint;
        context.ServiceConfiguration.Add(services => services.AddHttpClient(name).ConfigurePrimaryHttpMessageHandler(() => endpoint));
    }

    [Given(@"^the job ""([^""]+)"" sends its result to ""([^""]+)"" at ""([^""]+)""$")]
    public void GivenTheJobSendsItsResult(string job, string client, string path)
        => context.CronlynConfiguration.Add(c => c.AddJob<ResultTestJob, JsonObject?, JsonNode?>(job, j => j.SendResultTo(client, path)));

    [Given(@"^the job ""([^""]+)"" returns no result and sends its result to ""([^""]+)"" at ""([^""]+)""$")]
    public void GivenAJobWithNoResultSendsItsResult(string job, string client, string path)
        => context.RegisterJob(job, j => j.SendResultTo(client, path));

    // Scoped, so it wins over the shared step, which lets the start's exception propagate.
    [When(@"^the application starts$")]
    public async Task WhenTheApplicationStarts()
    {
        try
        {
            await context.EnsureStartedAsync();
        }
        catch (CronlynException exception)
        {
            context.LastException = exception;
        }
    }

    [Then(@"^startup fails with ""([^""]+)"" naming the client ""([^""]+)"" and the job ""([^""]+)""$")]
    public void ThenStartupFailsNamingTheClientAndTheJob(string code, string client, string job)
    {
        var exception = context.LastException.ShouldBeOfType<CronlynException>();
        exception.Code.ShouldBe(code);
        exception.Message.ShouldBe($"The job '{job}' sends its result to the HTTP client '{client}', which has no absolute base address.");
    }

    [Then(@"^startup fails with ""([^""]+)"" saying the client ""([^""]+)"" must use HTTPS$")]
    public void ThenStartupFailsSayingTheClientMustUseHttps(string code, string client)
    {
        var exception = context.LastException.ShouldBeOfType<CronlynException>();
        exception.Code.ShouldBe(code);
        exception.Message.ShouldStartWith($"The HTTP client '{client}' must use HTTPS");
    }

    [Then(@"^startup fails with ""([^""]+)"" saying ""([^""]+)"" returns no result to send$")]
    public void ThenStartupFailsSayingTheJobReturnsNoResult(string code, string job)
    {
        var exception = context.LastException.ShouldBeOfType<CronlynException>();
        exception.Code.ShouldBe(code);
        exception.Message.ShouldBe($"The job '{job}' returns no result to send.");
    }
}
