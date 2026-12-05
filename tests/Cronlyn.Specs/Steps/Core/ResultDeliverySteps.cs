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
}
