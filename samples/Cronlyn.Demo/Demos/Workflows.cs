using Cronlyn.Workflows;

namespace Cronlyn.Demo.Demos;

// Shows: durable workflows (Cronlyn.Workflows).
// - "publish-article": fetch and summarize steps, then a human approval step (72 h timeout). The workflow waits WaitingForApproval
//   without holding a worker. Sign in as the demo approver on the home page, open /cronlyn/approvals, and approve or reject it:
//   the workflow resumes and publishes (or notifies the author). A new article starts only when none is waiting.
// - "fulfill-order": waits for the external event "payment-confirmed" for its order. POST /demo/orders/{id}/payment publishes it; the
//   demo also confirms the previous round's order itself, so one order is always waiting.
// Visible: /cronlyn/approvals, /cronlyn/jobs/publish-article and /cronlyn/jobs/fulfill-order (one execution per resume).

public sealed record ArticleRequest(string Url);

public sealed class ArticleDesk(ILogger<ArticleDesk> logger)
{
    public async Task<string> FetchAsync(string url, CancellationToken cancellationToken)
    {
        await Task.Delay(500, cancellationToken);
        return $"Draft fetched from {url}";
    }

    public async Task<string> SummarizeAsync(string text, CancellationToken cancellationToken)
    {
        await Task.Delay(500, cancellationToken);
        return $"Summary of: {text}";
    }

    public Task PublishAsync(string summary, string? comment, CancellationToken cancellationToken)
    {
        logger.LogInformation("Published '{Summary}' (approver's comment: {Comment})", summary, comment);
        return Task.CompletedTask;
    }

    public Task NotifyAuthorAsync(string url, ApprovalState state, CancellationToken cancellationToken)
    {
        logger.LogInformation("Told the author of {Url} that the article was {State}", url, state);
        return Task.CompletedTask;
    }
}

public sealed class PublishArticle(ArticleDesk articles) : IWorkflow<ArticleRequest>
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

public sealed record Order(int Id);

public sealed record PaymentConfirmed(int OrderId, decimal Amount);

public sealed class FulfillOrder(ILogger<FulfillOrder> logger) : IWorkflow<Order>
{
    public async Task RunAsync(Order input, WorkflowContext workflow, CancellationToken cancellationToken)
    {
        await workflow.StepAsync("pick", ct => Task.Delay(300, ct), cancellationToken);
        var payment = await workflow.WaitForEventAsync<PaymentConfirmed>("payment-confirmed", $"order-{input.Id}", cancellationToken);
        await workflow.StepAsync("ship", ct =>
        {
            logger.LogInformation("Shipping order {OrderId}, paid {Amount} EUR", payment.OrderId, payment.Amount);
            return Task.CompletedTask;
        }, cancellationToken);
    }
}

public sealed class WorkflowsDemo : IDemo
{
    private int? _waitingOrder;

    /// <summary>The order whose fulfill-order workflow waits for its payment-confirmed event (the home page's "Confirm payment" button).</summary>
    public int? WaitingOrder => _waitingOrder;

    public DemoInfo Info { get; } = new(
        "Durable workflows: human approval and external events",
        "publish-article waits for a human approval (approve it from the dashboard after signing in as the demo approver). fulfill-order waits for the payment-confirmed event; POST /demo/orders/{id}/payment publishes it.",
        "Approvals in the dashboard's top bar; the executions of publish-article and fulfill-order (one per resume).",
        "publish-article", "fulfill-order");

    public IReadOnlyList<string> Facts { get; private set; } = [];

    public void Register(CronlynBuilder cronlyn)
    {
        cronlyn.Services.AddScoped<ArticleDesk>();
        cronlyn.AddWorkflow<PublishArticle, ArticleRequest>("publish-article");
        cronlyn.AddWorkflow<FulfillOrder, Order>("fulfill-order");
    }

    public void Map(WebApplication app)
    {
        // An external system (a payment provider's webhook) confirms the payment: the waiting workflow resumes.
        app.MapPost("/demo/orders/{id:int}/payment", async (int id, HttpContext http, WorkflowClient workflows, CancellationToken cancellationToken) =>
        {
            await workflows.PublishEventAsync("payment-confirmed", $"order-{id}", new PaymentConfirmed(id, 42.50m), cancellationToken);

            // The home page's button posts a form and comes back to the page; curl and webhooks get 202.
            return http.Request.HasFormContentType ? Results.LocalRedirect($"/?paid={id}#try") : Results.Accepted();
        });
    }

    public async Task RunAsync(DemoRound round, CancellationToken cancellationToken)
    {
        var workflows = round.Services.GetRequiredService<WorkflowClient>();
        var approvals = round.Services.GetRequiredService<ApprovalService>();
        if ((await approvals.ListAsync(ApprovalState.Pending, cancellationToken: cancellationToken)).All(r => r.Source != "workflow"))
        {
            await workflows.StartAsync<PublishArticle>(new ArticleRequest($"https://example.com/blog/post-{round.Number}"), cancellationToken);
        }

        if (_waitingOrder is { } previous)
        {
            await workflows.PublishEventAsync("payment-confirmed", $"order-{previous}", new PaymentConfirmed(previous, 42.50m), cancellationToken);
        }

        _waitingOrder = Random.Shared.Next(10_000, 99_999);
        await workflows.StartAsync<FulfillOrder>(new Order(_waitingOrder.Value), cancellationToken);
        Facts = [$"Order {_waitingOrder} waits for its payment: curl -X POST http://localhost:5080/demo/orders/{_waitingOrder}/payment"];
    }
}
