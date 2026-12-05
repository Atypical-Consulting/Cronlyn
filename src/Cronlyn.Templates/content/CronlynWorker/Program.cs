using Cronlyn;
#if (UseEfCore)
using CronlynWorker;
using Microsoft.EntityFrameworkCore;
#endif
#if (Ai)
using System.ClientModel;
using System.ClientModel.Primitives;
using Microsoft.Extensions.AI;
using OpenAI;
#endif

var builder = WebApplication.CreateBuilder(args);

#if (UseSqlite)
builder.Services.AddDbContextPool<AppDbContext>(o => o.UseSqlite(builder.Configuration.GetConnectionString("cronlyn")));

#elif (UsePostgres)
builder.Services.AddDbContextPool<AppDbContext>(o => o.UseNpgsql(builder.Configuration.GetConnectionString("cronlyn")));

#elif (UseSqlServer)
builder.Services.AddDbContextPool<AppDbContext>(o => o.UseSqlServer(builder.Configuration.GetConnectionString("cronlyn")));

#elif (UseMySql)
builder.Services.AddDbContextPool<AppDbContext>(o => o.UseMySQL(builder.Configuration.GetConnectionString("cronlyn")!));

#endif
#if (Ai)
// The LLM behind the "default" model alias: any OpenAI-compatible endpoint, set in the "Llm" section of appsettings.json.
var llm = builder.Configuration.GetSection("Llm");
builder.Services.AddKeyedChatClient("llm", new OpenAIClient(
        new ApiKeyCredential(llm["ApiKey"] is { Length: > 0 } key ? key : "no-key"), // local servers ignore the key
        new OpenAIClientOptions
        {
            Endpoint = new Uri(llm["Endpoint"] ?? "http://localhost:1234/v1"),
            RetryPolicy = new ClientRetryPolicy(maxRetries: 0), // Cronlyn handles HTTP 429 itself
        })
    .GetChatClient(llm["Model"] ?? "qwen2.5-7b-instruct")
    .AsIChatClient());

#endif
builder.Services.AddCronlyn(cronlyn =>
{
#if (UseEfCore)
    cronlyn.UseEntityFrameworkCore<AppDbContext>();
#elif (UseRedis)
    cronlyn.UseRedis(builder.Configuration.GetConnectionString("cronlyn") ?? "localhost:6379");
#else
    cronlyn.UseInMemory(); // jobs are lost on restart
#endif
    cronlyn.AddHeartbeatJob(job => job.RunOn("* * * * *"));
#if (Ai)

    cronlyn.AddAI(ai => ai.AddModel("default", chatClientKey: "llm"));
    // Enqueue it with jobs.EnqueueAsync<SummarizeText>(new TextToSummarize("...")): an execution stops once it has used 2000 tokens.
    cronlyn.AddSummarizeTextJob(job => job.TokenBudget = 2_000);
#endif
#if (Mcp)

    // Agents can read every job, and schedule only the job types listed here.
    cronlyn.AddMcp();
    cronlyn.AddSecurity(s => s.ExposeJobs("heartbeat"));
#endif
#if (Dashboard)
    cronlyn.AddDashboard();
#endif
});
#if (Mcp)

// The MCP endpoint only accepts authenticated callers. This bearer-token scheme answers 401 until your app issues tokens
// (for example with MapIdentityApi); replace it with your own scheme (JWT bearer, Entra ID...) before you connect an agent.
builder.Services.AddAuthentication().AddBearerToken();
builder.Services.AddAuthorization();
#endif

var app = builder.Build();
#if (UseEfCore)

#if (UseSqlite)
// Creates the SQLite database with the Cronlyn tables. Switch to EF Core migrations once you add your own entities.
#else
// Creates the database with the Cronlyn tables if it does not exist. Switch to EF Core migrations once you add your own entities.
#endif
using (var scope = app.Services.CreateScope())
{
    scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.EnsureCreated();
}
#endif
#if (Dashboard)

// Answers local requests only until you configure cronlyn.AddSecurity(...): see the Security page of the docs.
app.MapCronlynDashboard();
#endif
#if (Mcp)

app.MapCronlynMcp(); // /cronlyn/mcp
#endif

app.Run();
