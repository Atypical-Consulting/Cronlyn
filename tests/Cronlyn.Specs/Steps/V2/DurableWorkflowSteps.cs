using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Cronlyn.Mcp;
using Cronlyn.Storage;
using Cronlyn.Workflows;
using ModelContextProtocol.Protocol;

namespace Cronlyn.Specs.Steps.V2;

/// <summary>V2 work package: DurableWorkflows.feature. The workflow is <see cref="TestWorkflow"/>, which interprets a plan of steps.</summary>
[Binding]
public sealed partial class DurableWorkflowSteps(CronlynTestContext context, V2Scenario scenario, Dashboard.DashboardDriver dashboard)
{
    private const string ApprovalStep = "await-approval";

    [Given(@"^a workflow with steps (.+)$")]
    public void GivenAWorkflowWithSteps(string names)
        => scenario.RegisterWorkflow(new([.. Quoted(names).Select(n => new TestWorkflowStep("step", n))]));

    [Given(@"^""([^""]+)"" and ""([^""]+)"" have completed$")]
    public async Task GivenStepsHaveCompleted(string first, string second)
    {
        // The process will crash during the step after them: its first run never finishes.
        var next = scenario.Plan!.Steps.SkipWhile(s => s.Name != second).Skip(1).First().Name;
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scenario.Recorder.Behaviours[next] = previousStarts =>
        {
            if (previousStarts > 0)
            {
                return Task.CompletedTask;
            }

            reached.TrySetResult();
            return Task.Delay(Timeout.Infinite, context.Runs.ScenarioEnd); // ignores its token, as a hung process would
        };

        var node = await context.EnsureStartedAsync();
        scenario.WorkflowId = await scenario.Workflows.StartAsync<TestWorkflow>(scenario.Plan);
        using (var kick = new CancellationTokenSource())
        {
            // WaitUntilIdleAsync makes the engine pick the workflow up at once; it never returns while the step hangs, so it is cancelled after.
            var idle = node.Scheduler.WaitUntilIdleAsync(kick.Token);
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await kick.CancelAsync();
            await Task.WhenAny(idle);
        }

        scenario.Recorder.Of(first).ShouldHaveSingleItem();
        scenario.Recorder.Of(second).ShouldHaveSingleItem();
        scenario.Recorder.Of(next).ShouldBeEmpty();
    }

    /// <summary>
    /// A crash: the host is disposed without a graceful stop, so its running workflow is never released by it. The process restarts as a new
    /// node (a restarted process gets a new node name), which marks the silent one dead after the node timeout and takes the workflow over.
    /// </summary>
    [When(@"^the process crashes and restarts$")]
    public async Task WhenTheProcessCrashesAndRestarts()
    {
        var crashed = context.FirstNode;
        context.Nodes.Remove(crashed);
        crashed.Host.Dispose();

        var execution = (await context.SharedInMemoryStorage.QueryJobsAsync(new JobQuery { JobName = TestWorkflow.Name })).Items.ShouldHaveSingleItem();
        execution.State.ShouldBe(JobState.Running); // not released: the crashed process could not say goodbye

        context.Nodes.Add(await context.StartNodeAsync(1));
        for (var elapsed = TimeSpan.Zero; elapsed < TimeSpan.FromSeconds(90); elapsed += TimeSpan.FromSeconds(30))
        {
            await context.AdvanceAsync(TimeSpan.FromSeconds(30)); // the node timeout (60 s), in steps a live node keeps up with
        }
    }

    [Then(@"^the workflow resumes at ""([^""]+)""$")]
    public async Task ThenTheWorkflowResumesAt(string step)
    {
        await context.RunPendingAsync(TimeSpan.FromMinutes(1));
        scenario.Recorder.StartsOf(step).ShouldBe(2); // the hung run, and the resumed one
        scenario.Recorder.Of(step).ShouldHaveSingleItem().Exception.ShouldBeNull();
        (await scenario.GetWorkflowAsync()).State.ShouldBe(WorkflowState.Succeeded);
    }

    [Then(@"^""([^""]+)"" and ""([^""]+)"" are not executed again$")]
    public void ThenStepsAreNotExecutedAgain(string first, string second)
    {
        scenario.Recorder.StartsOf(first).ShouldBe(1);
        scenario.Recorder.StartsOf(second).ShouldBe(1);
    }

    [Given(@"^a workflow step ""([^""]+)"" with a timeout of (\d+) hours$")]
    public void GivenAWorkflowStepWithATimeout(string step, int hours)
        => scenario.RegisterWorkflow(new([new("approval", step, hours), new("step", "publish")]));

    [When(@"^the workflow reaches that step$")]
    public Task WhenTheWorkflowReachesThatStep() => scenario.StartWorkflowAsync();

    [Given(@"^the workflow is waiting for approval$")]
    public async Task GivenTheWorkflowIsWaitingForApproval()
    {
        if (scenario.Plan is null)
        {
            GivenAWorkflowStepWithATimeout(ApprovalStep, 72);
        }

        await scenario.StartWorkflowAsync();
        (await scenario.GetWorkflowAsync()).State.ShouldBe(WorkflowState.WaitingForApproval);
    }

    [Then(@"^the workflow state is ""([^""]+)""$")]
    public async Task ThenTheWorkflowStateIs(string state)
        => (await scenario.GetWorkflowAsync()).State.ShouldBe(Enum.Parse<WorkflowState>(state));

    [Then(@"^it does not occupy a worker while it waits$")]
    public async Task ThenItDoesNotOccupyAWorkerWhileItWaits()
    {
        (await context.JobStorage.CountJobsAsync(new JobQuery { States = [JobState.Running, JobState.Enqueued] })).ShouldBe(0);
        // No order assumed: under the fake clock both executions share a creation time, so "newest first" ties.
        var states = (await context.Scheduler.GetExecutionsAsync(TestWorkflow.Name)).Select(e => e.State).ToList();
        states.Count(s => s == JobState.Succeeded).ShouldBe(1); // the run that reached the approval step
        states.Where(s => s != JobState.Succeeded).ShouldAllBe(s => s == JobState.Scheduled); // the approval's timeout
    }

    [Then(@"^the approval request is available from code, the dashboard and the MCP server$")]
    public async Task ThenTheApprovalRequestIsAvailable()
    {
        // Code: the workflow instance names its pending request, and ApprovalService reads it.
        var instance = await scenario.GetWorkflowAsync();
        var id = instance.ApprovalRequestId.ShouldBeOfType<long>();
        var approval = (await scenario.Approvals.GetAsync(id)).ShouldBeOfType<ApprovalRequest>();
        approval.State.ShouldBe(ApprovalState.Pending);
        var link = $"approvals/{id}";

        // Dashboard: its approval list page shows the request and links to it.
        await dashboard.AssertApprovalListedAsync(id, link);

        // MCP server: list_approvals.
        var result = await context.CallMcpToolAsync(McpToolNames.ListApprovals);
        result.IsError.ShouldNotBe(true, string.Join("\n", result.Content.OfType<TextContentBlock>().Select(t => t.Text)));
        var items = JsonNode.Parse(result.StructuredContent!.Value.GetRawText())!["items"]!.AsArray();
        items.ShouldContain(i => i!["id"]!.GetValue<long>() == id && i["link"]!.GetValue<string>() == link);
    }

    [When(@"^an authorized user approves with the comment ""([^""]+)""$")]
    public async Task WhenAnAuthorizedUserApproves(string comment)
    {
        var instance = await scenario.GetWorkflowAsync();
        await scenario.Approvals.ApproveAsync(instance.ApprovalRequestId!.Value, V2Scenario.User("alice", ApprovalService.DefaultApproverRole), comment);
        await context.WaitUntilIdleAsync();
    }

    [Then(@"^the next step receives the approval decision and comment$")]
    public void ThenTheNextStepReceivesTheApprovalDecisionAndComment()
    {
        var run = scenario.Recorder.Of("publish").ShouldHaveSingleItem();
        var decision = JsonSerializer.Deserialize<ApprovalDecision>(run.Input!, WorkflowStepRecorder.Json)!;
        decision.State.ShouldBe(ApprovalState.Approved);
        decision.DecidedBy.ShouldBe("alice");
        decision.Comment.ShouldBe("OK to publish");
    }

    [When(@"^an authorized user rejects with the comment ""([^""]+)""$")]
    public async Task WhenAnAuthorizedUserRejects(string comment)
    {
        var instance = await scenario.GetWorkflowAsync();
        var request = await scenario.Approvals.RejectAsync(instance.ApprovalRequestId!.Value, V2Scenario.User("alice", ApprovalService.DefaultApproverRole), comment);
        request.State.ShouldBe(ApprovalState.Rejected);
        await context.WaitUntilIdleAsync();
    }

    [Then(@"^the next step receives the rejection and comment$")]
    public void ThenTheNextStepReceivesTheRejectionAndComment()
    {
        var run = scenario.Recorder.Of("publish").ShouldHaveSingleItem();
        var decision = JsonSerializer.Deserialize<ApprovalDecision>(run.Input!, WorkflowStepRecorder.Json).ShouldNotBeNull();
        (decision.State, decision.IsApproved, decision.DecidedBy, decision.Comment).ShouldBe((ApprovalState.Rejected, false, "alice", "Not this week"));
    }

    [When(@"^a user without the approval permission approves$")]
    public async Task WhenAUserWithoutTheApprovalPermissionApproves()
    {
        var instance = await scenario.GetWorkflowAsync();
        try
        {
            context.LastResult = await scenario.Approvals.ApproveAsync(instance.ApprovalRequestId!.Value, V2Scenario.User("mallory"), "looks fine");
        }
        catch (CronlynException e)
        {
            context.LastException = e;
        }

        await context.WaitUntilIdleAsync();
    }

    [Then(@"^the approval is refused$")]
    public async Task ThenTheApprovalIsRefused()
    {
        var error = context.LastException.ShouldBeOfType<CronlynException>();
        error.Code.ShouldBe(CronlynErrorCodes.ApprovalForbidden);
        var instance = await scenario.GetWorkflowAsync();
        (await scenario.Approvals.GetAsync(instance.ApprovalRequestId!.Value))!.State.ShouldBe(ApprovalState.Pending);
        scenario.Recorder.Of("publish").ShouldBeEmpty();
    }

    [When(@"^the clock advances by (\d+) hours with no answer$")]
    public async Task WhenTheClockAdvancesWithNoAnswer(int hours)
    {
        // Still waiting one second before the timeout...
        await context.AdvanceAsync(TimeSpan.FromHours(hours) - TimeSpan.FromSeconds(1));
        scenario.Recorder.Of(TestWorkflow.TimeoutBranch).ShouldBeEmpty();
        (await scenario.GetWorkflowAsync()).State.ShouldBe(WorkflowState.WaitingForApproval);

        // ...and expired at the timeout.
        await context.AdvanceAsync(TimeSpan.FromSeconds(1));
    }

    [Then(@"^the timeout branch runs$")]
    public void ThenTheTimeoutBranchRuns()
    {
        scenario.Recorder.Of(TestWorkflow.TimeoutBranch).ShouldHaveSingleItem();
        scenario.Recorder.Of("publish").ShouldBeEmpty();
    }

    [Then(@"^the workflow records ""([^""]+)""$")]
    public async Task ThenTheWorkflowRecords(string kind)
        => (await scenario.GetWorkflowAsync()).History.ShouldContain(e => e.Kind == Enum.Parse<WorkflowEventKind>(kind));

    [Given(@"^a workflow step waits for event ""([^""]+)"" with correlation id ""([^""]+)""$")]
    public async Task GivenAWorkflowStepWaitsForEvent(string eventName, string correlationId)
    {
        scenario.RegisterWorkflow(new([new("event", eventName, CorrelationId: correlationId), new("step", "ship-order")]));
        await scenario.StartWorkflowAsync();
        (await scenario.GetWorkflowAsync()).State.ShouldBe(WorkflowState.WaitingForEvent);
    }

    [When(@"^an event ""([^""]+)"" with correlation id ""([^""]+)"" is published$")]
    public async Task WhenAnEventIsPublished(string eventName, string correlationId)
    {
        await scenario.Workflows.PublishEventAsync(eventName, correlationId, new { orderId = correlationId, amount = 42.5 });
        await context.WaitUntilIdleAsync();
    }

    [Then(@"^the workflow resumes with the event payload$")]
    public async Task ThenTheWorkflowResumesWithTheEventPayload()
    {
        var run = scenario.Recorder.Of("ship-order").ShouldHaveSingleItem();
        var payload = JsonNode.Parse(run.Input!)!;
        payload["orderId"]!.GetValue<string>().ShouldBe("order-981");
        payload["amount"]!.GetValue<double>().ShouldBe(42.5);
        (await scenario.GetWorkflowAsync()).State.ShouldBe(WorkflowState.Succeeded);
    }

    [Then(@"^the workflow run is still stored$")]
    public async Task ThenTheWorkflowRunIsStillStored() => (await scenario.GetWorkflowAsync()).State.ShouldBe(WorkflowState.Succeeded);

    [Then(@"^the workflow run, its steps and its event waiter are no longer stored$")]
    public async Task ThenTheWorkflowRunItsStepsAndItsEventWaiterAreNoLongerStored()
    {
        var id = scenario.WorkflowId!;
        (await scenario.Workflows.GetAsync(id)).ShouldBeNull();
        (await context.JobStorage.GetValueAsync($"cronlyn:workflow:{id}", "step:ship-order")).ShouldBeNull();
        (await context.JobStorage.GetValueAsync($"cronlyn:workflow:{id}", "step:event:payment-confirmed:order-981")).ShouldBeNull();
        (await context.JobStorage.GetValueAsync("cronlyn:workflow-events", "waiter:payment-confirmed:order-981")).ShouldBeNull();
    }

    private static List<string> Quoted(string text) => [.. QuotedPattern().Matches(text).Select(m => m.Groups[1].Value)];

    [GeneratedRegex(@"""([^""]+)""")]
    private static partial Regex QuotedPattern();
}
