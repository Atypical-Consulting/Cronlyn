using System.Net;
using AngleSharp.Html.Parser;
using Cronlyn.Specs.Steps.Dashboard;
using Cronlyn.Storage;
using ModelContextProtocol.Protocol;

namespace Cronlyn.Specs.Steps.Security;

/// <summary>Payloads hidden from users without <c>PayloadPermission</c> (Dashboard, MCPServer).</summary>
[Binding]
public sealed class PayloadVisibilitySteps(CronlynTestContext context, DashboardDriver dashboard)
{
    [Given(@"^payloads are visible with ""([^""]+)""$")]
    public void GivenPayloadsAreVisibleWith(string permission)
        => context.ConfigureSecurity(s => s.PayloadPermission = CronlynAuthorization.Parse(permission)!.Value);

    [Given(@"^""([^""]+)"" was enqueued with the payload (\{.*\})$")]
    public async Task GivenEnqueuedWithThePayload(string name, string payload)
    {
        var now = context.Clock.GetUtcNow();
        var id = JobId.New(context.Clock);
        await context.SharedInMemoryStorage.EnqueueAsync(new NewJob
        {
            Id = id, JobName = name, State = JobState.Scheduled, CreatedAt = now, DueAt = now.AddHours(1), Payload = payload,
        });
        context.LastJobId = id;
    }

    [When(@"^a user with ""([^""]+)"" opens the execution of ""[^""]+""$")]
    public async Task WhenAUserOpensTheExecution(string permissions)
    {
        var granted = permissions.Split(',').Aggregate(CronlynPermissions.None, (p, name) => p | CronlynAuthorization.Parse(name)!.Value);
        context.ConfigureSecurity(s => s.MapRole("reader", granted));
        var response = await dashboard.GetAsync($"/cronlyn/executions/{context.LastJobId}", "reader@example.com;reader");
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        context.LastResult = await response.Content.ReadAsStringAsync();
    }

    [Then(@"^the payload reads (.+)$")]
    public void ThenThePayloadReads(string expected)
    {
        var shown = context.LastResult switch
        {
            CallToolResult result => result.StructuredContent!.Value.GetProperty("payload").GetString(),
            string html => new HtmlParser().ParseDocument(html).QuerySelector("[data-payload]")!.TextContent,
            var other => throw new InvalidOperationException($"No payload in {other}."),
        };
        shown.ShouldBe(expected);
    }
}
