using Cronlyn.Demo;
using Cronlyn.Demo.Demos;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

// One small file per feature in Demos/: the jobs it registers, the activity it seeds, and where to see it.
DemoArea[] areas =
[
    new("Basics", "Typed jobs, delays, cron schedules in a time zone, schedules written in plain English.",
        new TypedJobsDemo(), new DelayedJobsDemo(), new CronJobsDemo(), new NaturalLanguageDemo()),
    new("Reliability", "What happens when jobs fail, run long, pile up or arrive twice.",
        new RetriesDemo(), new DoNotRetryDemo(), new IdempotencyDemo(), new TimeoutsDemo(), new CancellationDemo(), new ConcurrencyDemo(),
        new PriorityDemo(), new TimeToLiveDemo(), new OverlapDemo(), new MisfireDemo(), new MiddlewareDemo(), new PayloadVersioningDemo()),
    new("Chains and workflows", "Jobs that hand their output on, fan out and back in, or wait for a person or an external event.",
        new ChainingDemo(), new FanOutDemo(), new WorkflowsDemo()),
    new("LLM jobs", "Model calls as jobs: structured output, token budgets, rate limits, cost limits, fallback, tools.",
        new LlmJobsDemo(), new LlmRateLimitsDemo(), new LlmBudgetsDemo(), new LlmFallbackDemo(), new LlmToolsDemo(), new FailureDiagnosisDemo()),
    new("Agents and operations", "An MCP server for agents, OpenTelemetry and a health check.",
        new McpDemo(), new ObservabilityDemo(builder.Configuration)),
];
IDemo[] demos = [.. areas.SelectMany(a => a.Demos)];

// SQLite by default (cronlyn-demo.db next to the project); PostgreSQL when ConnectionStrings:postgres is set.
var postgres = builder.Configuration.GetConnectionString("postgres");
builder.Services.AddDbContext<DemoDbContext>(o =>
{
    if (string.IsNullOrWhiteSpace(postgres))
    {
        o.UseSqlite(builder.Configuration.GetConnectionString("sqlite"));
    }
    else
    {
        o.UseNpgsql(postgres);
    }
});

builder.AddDemoChatClients();
builder.Services.AddCronlyn(cronlyn =>
{
    cronlyn.UseEntityFrameworkCore<DemoDbContext>();
    cronlyn.Queues = ["critical", "default", "ai", "ai-capped", "bulk"];
    cronlyn.Node.Workers = builder.Configuration.GetValue("Demo:Workers", 8);
    cronlyn.Security(DemoAuth.Permissions); // the demo's roles → permissions, for the dashboard, MCP and approvals
    foreach (var demo in demos)
    {
        demo.Register(cronlyn);
    }
});
builder.Services.AddCronlynDashboard();
builder.AddDemoAuth();
builder.Services.AddSingleton<IReadOnlyList<IDemo>>(demos);
builder.Services.AddHostedService<ActivityGenerator>();

var app = builder.Build();

// Creates the database with the Cronlyn tables. A real app uses EF Core migrations.
using (var scope = app.Services.CreateScope())
{
    scope.ServiceProvider.GetRequiredService<DemoDbContext>().Database.EnsureCreated();
}

// Local visitors are signed in as demo-operator (DemoAuth, dev only); approving needs the demo approver sign-in.
app.MapCronlynDashboard();
app.MapDemoSignIn();
// The home page's stylesheet, script, fonts (SIL OFL) and favicon, from wwwroot/.
app.UseStaticFiles();
app.MapHomePage(areas);
foreach (var demo in demos)
{
    demo.Map(app);
}

// Off by default. The container image and the dev container turn it on: through port publishing no request is local.
var trustNonLocalVisitors = app.Configuration.GetValue<bool>(DemoVisitors.TrustNonLocalVisitorsKey);

app.Lifetime.ApplicationStarted.Register(() =>
{
    if (trustNonLocalVisitors)
    {
        app.Logger.LogWarning(
            "Demo:TrustNonLocalVisitors is ON: every visitor is signed in as demo-operator and the MCP demo token is accepted from any address. "
            + "Anyone who can reach this port can retry, trigger and delete jobs; for local containers only, never on a host others can reach.");
    }

    // In a container the app listens on http://[::]:8080: print an address a browser opens.
    var url = (app.Urls.FirstOrDefault() ?? "http://localhost:5080").Replace("[::]", "localhost", StringComparison.Ordinal);
    Console.WriteLine($"""

        Cronlyn demo is running.
          Home page:   {url}/
          Dashboard:   {url}/cronlyn
          Health:      {url}/health
          MCP server:  {url}/cronlyn/mcp
          MCP token:   {DemoAuth.Token(app.Configuration)}   (DEV ONLY, accepted {(trustNonLocalVisitors ? "FROM ANY ADDRESS" : "from this machine only")}; Demo:Mcp:Token)
          LLM:         {(DemoChatClients.UsesRealModel(app.Configuration) ? $"{app.Configuration["Llm:Model"]} at {app.Configuration["Llm:Endpoint"]}" : "scripted demo model (set Llm:Endpoint and Llm:Model for a real one)")}

        """);
});

app.Run();
