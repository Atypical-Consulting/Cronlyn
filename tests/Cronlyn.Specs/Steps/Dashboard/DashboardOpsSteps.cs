using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Bunit;
using Cronlyn.Dashboard.Internal.Pages;
using Cronlyn.Specs.Steps.Shared;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;

namespace Cronlyn.Specs.Steps.Dashboard;

/// <summary>Dashboard.feature: queue pauses with a reason, the Needs attention panel and Run again.</summary>
[Binding]
public sealed partial class DashboardOpsSteps(CronlynTestContext context, DashboardDriver dashboard, OpsState ops)
{
    [When(@"^""([^""]+)"" pauses the queue ""([^""]+)"" on the dashboard with the reason ""([^""]+)""$")]
    public async Task WhenAUserPausesTheQueue(string user, string queue, string reason)
    {
        await dashboard.BunitAsync();
        dashboard.Authorization!.SetAuthorized(user);
        var page = await dashboard.RenderAsync<QueuesPage>();
        await page.Find($"tr[data-queue='{queue}'] [data-act='pause']").ClickAsync(new MouseEventArgs()); // opens the row's reason form
        await page.Find($"[data-queue-form='{queue}'] input[name='reason']").ChangeAsync(new ChangeEventArgs { Value = reason });
        page.Find($"[data-queue-form='{queue}'] button[type='submit']").TextContent.Trim().ShouldBe("Pause queue");
        await page.Find($"[data-queue-form='{queue}'] form").SubmitAsync();
        page.FindAll(".alert").ShouldBeEmpty();
    }

    [Then(@"^the Queues page shows ""([^""]+)"" as ""([^""]+)""$")]
    public async Task ThenTheQueuesPageShows(string queue, string text)
    {
        var page = await dashboard.RenderAsync<QueuesPage>();
        // A paused queue's line ("Paused by ..."), or the status of an active one.
        page.WaitForAssertion(() =>
            Text((page.Find($"tr[data-queue='{queue}']").QuerySelector("[data-queue-pause]") ?? page.Find($"tr[data-queue='{queue}'] [data-queue-status]")).TextContent).ShouldBe(text));
    }

    [When(@"^an operator opens ""/cronlyn""$")]
    public Task WhenAnOperatorOpensTheHomePage() => dashboard.RenderAsync<Home>();

    [Then(@"^the ""Needs attention"" panel lists ""([^""]+)"" as failing, its (\d+) dead-lettered jobs, and the paused queue ""([^""]+)"" with its reason$")]
    public void ThenTheNeedsAttentionPanelLists(string name, int dead, string queue)
    {
        var page = dashboard.Page!;
        page.WaitForAssertion(() =>
        {
            // Most serious first: the alert rules' Failing item, then the dead letters, then the pause.
            page.FindAll("[data-health]").Select(i => (i.GetAttribute("data-health"), i.GetAttribute("data-target")))
                .ShouldBe([("Failing", name), ("DeadLettered", name), ("QueuePaused", queue)]);
            page.Find($"[data-health='Failing'][data-target='{name}'] [data-health-message]").TextContent.ShouldStartWith($"{name} is failing", Case.Sensitive);

            var paused = page.Find($"[data-health='QueuePaused'][data-target='{queue}']");
            paused.TextContent.ShouldContain(ops.PauseReason.ShouldNotBeNull());
            paused.QuerySelector("a")!.GetAttribute("href").ShouldBe($"runs?queue={queue}");

            var deadLettered = page.Find($"[data-health='DeadLettered'][data-target='{name}']");
            deadLettered.TextContent.ShouldContain($"'{name}' has {dead} dead-lettered jobs.");
            deadLettered.QuerySelector("a")!.GetAttribute("href").ShouldBe($"dead-letters?name={name}");
        });
    }

    [Given(@"^""([^""]+)"" succeeded after 1 attempt with the payload (\{.*\})$")]
    public async Task GivenSucceededWithThePayload(string name, string payload)
    {
        await context.EnqueueAsync(name, JsonNode.Parse(payload)!.AsObject());
        await context.WaitUntilIdleAsync();
        var job = (await context.JobStorage.GetJobAsync(context.LastJobId!.Value)).ShouldNotBeNull();
        (job.State, job.Attempt).ShouldBe((JobState.Succeeded, 1));
    }

    [Then(@"^a new ""([^""]+)"" execution is enqueued with the payload (\{.*\})$")]
    public async Task ThenANewExecutionIsEnqueuedWithThePayload(string name, string payload)
    {
        var jobs = (await context.JobStorage.QueryJobsAsync(new Cronlyn.Storage.JobQuery { JobName = name })).Items;
        var copy = jobs.Where(j => j.Id != context.LastJobId).ShouldHaveSingleItem();
        JsonNode.DeepEquals(JsonNode.Parse(copy.Payload!), JsonNode.Parse(payload)).ShouldBeTrue(copy.Payload);
    }

    [Then(@"^the succeeded execution is unchanged$")]
    public async Task ThenTheSucceededExecutionIsUnchanged()
    {
        var job = (await context.JobStorage.GetJobAsync(context.LastJobId!.Value)).ShouldNotBeNull();
        (job.State, job.Attempt).ShouldBe((JobState.Succeeded, 1));
    }

    /// <summary>The text as a reader sees it: runs of white space as one space.</summary>
    private static string Text(string html) => Spaces().Replace(html, " ").Trim();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
