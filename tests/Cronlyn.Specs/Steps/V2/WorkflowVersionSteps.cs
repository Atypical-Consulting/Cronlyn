using System.Text.RegularExpressions;
using Cronlyn.Storage;
using Cronlyn.Workflows;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Specs.Steps.V2;

/// <summary>
/// DurableWorkflows.feature, workflow versioning: <see cref="TestWorkflowV1"/> and <see cref="TestWorkflowV2"/> under one name. A deployment
/// restarts the nodes with the versions <see cref="TestWorkflowVersions.Deployed"/> lists.
/// </summary>
[Binding]
public sealed partial class WorkflowVersionSteps(CronlynTestContext context, V2Scenario scenario)
{
    private readonly TestWorkflowVersions _versions = new();

    [Given(@"^version 1 of the workflow has the steps (.+)$")]
    public void GivenVersion1OfTheWorkflowHasTheSteps(string steps)
    {
        _versions.Code[1] = Plan(steps);
        _versions.Deployed.Add(1);
        context.ServiceConfiguration.Add(services => services.AddSingleton(scenario.Recorder).AddSingleton(_versions));
        context.CronlynConfiguration.Add(cronlyn =>
        {
            if (_versions.Deployed.Contains(1))
            {
                cronlyn.AddWorkflow<TestWorkflowV1, string>(TestWorkflow.Name, 1);
            }

            if (_versions.Deployed.Contains(2))
            {
                cronlyn.AddWorkflow<TestWorkflowV2, string>(TestWorkflow.Name, 2);
            }
        });
    }

    [Given(@"^a run started on version 1 is waiting for approval$")]
    public async Task GivenARunStartedOnVersion1IsWaitingForApproval()
    {
        await context.EnsureStartedAsync();
        scenario.WorkflowId = await scenario.Workflows.StartAsync<TestWorkflowV1>("run");
        await context.WaitUntilIdleAsync();
        var run = await scenario.GetWorkflowAsync();
        run.State.ShouldBe(WorkflowState.WaitingForApproval);
        run.Version.ShouldBe(1);
        scenario.Recorder.Of("fetch").Count.ShouldBe(1);
    }

    [When(@"^version 2 is deployed with the steps (.+), (next to|without) version 1$")]
    public async Task WhenVersion2IsDeployed(string steps, string withVersion1)
    {
        _versions.Code[2] = Plan(steps);
        _versions.Deployed.Add(2);
        if (withVersion1 == "without")
        {
            _versions.Deployed.Remove(1);
        }

        await context.RestartAsync();
    }

    [Then(@"^the run finishes on version 1$")]
    public async Task ThenTheRunFinishesOnVersion1()
    {
        var run = await scenario.GetWorkflowAsync();
        run.State.ShouldBe(WorkflowState.Succeeded);
        run.Version.ShouldBe(1);
        scenario.Recorder.Of("fetch").Count.ShouldBe(1);
        scenario.Recorder.Of("publish").Count.ShouldBe(1);
    }

    [Then(@"^""([^""]+)"" is not executed$")]
    public void ThenTheStepIsNotExecuted(string step) => scenario.Recorder.StartsOf(step).ShouldBe(0);

    [Then(@"^the workflow job is dead-lettered with the error code ""([^""]+)"" after (\d+) attempts?$")]
    public async Task ThenTheWorkflowJobIsDeadLettered(string code, int attempts)
    {
        var jobs = (await context.SharedInMemoryStorage.QueryJobsAsync(new JobQuery { JobName = TestWorkflow.Name, States = [JobState.DeadLettered] })).Items;
        var job = jobs.ShouldHaveSingleItem();
        job.ErrorCode.ShouldBe(code);
        (await context.SharedInMemoryStorage.GetAttemptsAsync(job.Id)).Count.ShouldBe(attempts);
        scenario.Recorder.Of("publish").ShouldBeEmpty();
        scenario.Recorder.StartsOf("summarize").ShouldBe(0);
    }

    private static TestWorkflowPlan Plan(string steps)
        => new([.. QuotedPattern().Matches(steps).Select(m => m.Groups[1].Value)
            .Select(name => new TestWorkflowStep(name == "await-approval" ? "approval" : "step", name))]);

    [GeneratedRegex(@"""([^""]+)""")]
    private static partial Regex QuotedPattern();
}
