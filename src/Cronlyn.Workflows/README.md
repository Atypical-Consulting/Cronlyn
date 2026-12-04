# Cronlyn.Workflows

Durable workflows for Cronlyn. **v2**: designed and specified, outside the v1 scope; the API can change. A workflow is a series of persisted steps: after a crash it resumes without redoing finished steps, and it can wait days for a human approval or an external event. Each run executes as a Cronlyn job, with the same retry and dead letter handling.

```bash
dotnet add package Cronlyn.Workflows --prerelease
```

```csharp
public sealed class PublishArticle(IArticles articles) : IWorkflow<ArticleRequest>
{
    public async Task RunAsync(ArticleRequest input, WorkflowContext workflow, CancellationToken cancellationToken)
    {
        var text = await workflow.StepAsync("fetch", ct => articles.FetchAsync(input.Url, ct), cancellationToken);
        var summary = await workflow.StepAsync("summarize", ct => articles.SummarizeAsync(text, ct), cancellationToken);

        var decision = await workflow.WaitForApprovalAsync("await-approval", timeout: TimeSpan.FromHours(72), cancellationToken: cancellationToken);
        if (!decision.IsApproved)
        {
            await workflow.StepAsync("notify-author", ct => articles.NotifyAuthorAsync(input.Url, decision.State, ct), cancellationToken);
            return;
        }

        await workflow.StepAsync("publish", ct => articles.PublishAsync(summary, decision.Comment, ct), cancellationToken);
    }
}
```

Register it under a name, then start runs with the scoped `WorkflowClient`:

```csharp
cronlyn.AddWorkflow<PublishArticle, ArticleRequest>("publish-article");
```

```csharp
string workflowId = await workflows.StartAsync<PublishArticle>(new ArticleRequest("https://example.com/post"));
```

Docs: [Chaining and workflows](https://atypical-consulting.github.io/Cronlyn/docs/workflows.html). Source and issues: [github.com/Atypical-Consulting/Cronlyn](https://github.com/Atypical-Consulting/Cronlyn). MIT.
