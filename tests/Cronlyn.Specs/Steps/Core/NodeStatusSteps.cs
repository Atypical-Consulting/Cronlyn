using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Cronlyn.Specs.Steps.Core;

/// <summary>NodeStatus.feature: the process's own node, <see cref="ICronlynNode"/>, resolved from a real host. See STEPS.md.</summary>
[Binding]
[Scope(Feature = "Node status")]
public sealed class NodeStatusSteps(CronlynTestContext context)
{
    private const string Welcome = "send-welcome-email";
    private const string Import = "import-catalog";

    private readonly List<Exception> _thrown = [];
    private TestRun? _importRun;

    private ICronlynNode Node => context.FirstNode.Host.Services.GetRequiredService<ICronlynNode>();

    private StorageProbe Probe => (StorageProbe)(object)context.ProbedStorage;

    [Given(@"^an application whose node is named ""([^""]+)""$")]
    public void GivenAnApplicationWhoseNodeIsNamed(string name)
    {
        context.CronlynConfiguration.Add(cronlyn => cronlyn.Node.Name = name);
        context.EnsureJobRegistered(Welcome);
        context.RegisterJob(Import);
        context.Runs.SetBehaviour(Import, run => run.BlockUntilCancelled());
    }

    [Given(@"^an application whose node is named ""([^""]+)"" and has started$")]
    public async Task GivenAnApplicationWhoseNodeIsNamedAndHasStarted(string name)
    {
        GivenAnApplicationWhoseNodeIsNamed(name);
        await context.EnsureStartedAsync();
    }

    [Given(@"^an application configured with Cronlyn in client mode$")]
    public void GivenAnApplicationConfiguredWithCronlynInClientMode()
    {
        context.ClientMode = true;
        context.EnsureJobRegistered(CronlynTestContext.DefaultJobName);
    }

    [When(@"^the host has started$")]
    public Task WhenTheHostHasStarted() => context.EnsureStartedAsync();

    [When(@"^the host is built but not started$")]
    public Task WhenTheHostIsBuiltButNotStarted() => BuildWithoutStartingAsync();

    [When(@"^the host starts$")]
    public async Task WhenTheHostStarts()
    {
        await BuildWithoutStartingAsync();
        await context.FirstNode.Host.StartAsync();
    }

    [When(@"^the host stops$")]
    public async Task WhenTheHostStops()
    {
        try
        {
            await context.FirstNode.Host.StopAsync();
        }
        catch (Exception exception)
        {
            _thrown.Add(exception);
        }
    }

    [Given(@"^""([^""]+)"" is enqueued$")]
    public async Task GivenIsEnqueued(string name)
    {
        await BuildWithoutStartingAsync();
        await context.EnqueueAsync(name);
    }

    [When(@"^""([^""]+)"" is enqueued$")]
    public async Task WhenIsEnqueued(string name) => await context.EnqueueAsync(name);

    [Given(@"^""([^""]+)"" is running on ""([^""]+)"" and honours its cancellation token$")]
    public async Task GivenIsRunningOnAndHonoursItsCancellationToken(string name, string node)
    {
        var id = await context.EnqueueAsync(name);
        await context.WaitUntilIdleAsync();
        _importRun = await context.Runs.WaitForRunAsync(r => r.JobId == id);
    }

    [When(@"^the current node is stopped$")]
    public async Task WhenTheCurrentNodeIsStopped()
    {
        var stopped = Node.StopAsync();
        if (_importRun is not null)
        {
            // The running job gets the host's shutdown timeout, on the fake clock.
            var grace = context.FirstNode.Host.Services.GetRequiredService<IOptions<HostOptions>>().Value.ShutdownTimeout;
            await context.Clock.TimerAsync(t => t.Due == grace, "the node is stopping");
            context.Clock.SetUtcNow(context.Clock.GetUtcNow() + grace);
        }

        await stopped;
    }

    [When(@"^the current node is stopped again$")]
    public async Task WhenTheCurrentNodeIsStoppedAgain()
    {
        try
        {
            await Node.StopAsync();
        }
        catch (Exception exception)
        {
            _thrown.Add(exception);
        }
    }

    [When(@"^the current node is stopped before the host starts$")]
    public async Task WhenTheCurrentNodeIsStoppedBeforeTheHostStarts()
    {
        await BuildWithoutStartingAsync();
        await Node.StopAsync();
    }

    [Then(@"^the current node's id is ""([^""]+)""$")]
    public void ThenTheCurrentNodesIdIs(string id) => Node.NodeId.ShouldBe(id);

    [Then(@"^the current node is running$")]
    public void ThenTheCurrentNodeIsRunning() => Node.IsRunning.ShouldBeTrue();

    [Then(@"^the current node is not running$")]
    public void ThenTheCurrentNodeIsNotRunning() => Node.IsRunning.ShouldBeFalse();

    [Then(@"^GetNodesAsync lists ""([^""]+)"" as ""([^""]+)""$")]
    public async Task ThenGetNodesAsyncLists(string id, string status)
    {
        var nodes = await context.Scheduler.GetNodesAsync();
        nodes.Single(n => n.NodeId == id).Status.ToString().ShouldBe(status);
    }

    [Then(@"^""([^""]+)"" is still ""([^""]+)""$")]
    public async Task ThenIsStill(string name, string state)
        => (await context.FindLatestJobAsync(name))!.State.ToString().ShouldBe(state);

    [Then(@"^the host is still running$")]
    public async Task ThenTheHostIsStillRunning()
    {
        // The host's lifetime has not ended: its stopping token is not cancelled and the container still resolves services.
        var lifetime = context.FirstNode.Host.Services.GetRequiredService<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.IsCancellationRequested.ShouldBeFalse();
        (await context.Scheduler.GetNodesAsync()).ShouldNotBeEmpty();
    }

    [Then(@"^the cancellation token of ""([^""]+)"" was signalled$")]
    public void ThenTheCancellationTokenWasSignalled(string name)
        => _importRun.ShouldNotBeNull().CancellationToken.IsCancellationRequested.ShouldBeTrue();

    [Then(@"^""([^""]+)"" is no longer ""([^""]+)""$")]
    public async Task ThenIsNoLonger(string name, string state)
        => (await context.FindLatestJobAsync(name))!.State.ToString().ShouldNotBe(state);

    [Then(@"^no exception was thrown$")]
    public void ThenNoExceptionWasThrown() => _thrown.ShouldBeEmpty();

    [Then(@"^""([^""]+)"" was recorded as stopped once$")]
    public void ThenWasRecordedAsStoppedOnce(string id) => Probe.StoppedNodes.Count(n => n == id).ShouldBe(1);

    [Then(@"^no ICronlynNode is registered$")]
    public void ThenNoICronlynNodeIsRegistered() => context.FirstNode.Host.Services.GetService<ICronlynNode>().ShouldBeNull();

    /// <summary>Builds the scenario's single node once, leaving its host unstarted.</summary>
    private async Task BuildWithoutStartingAsync()
    {
        if (!context.IsStarted)
        {
            context.Nodes.Add(await context.StartNodeAsync(0, start: false));
        }
    }
}
