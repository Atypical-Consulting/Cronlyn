using Cronlyn;
using CronlynWorker;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDbContext<AppDbContext>(o => o.UseSqlite(builder.Configuration.GetConnectionString("cronlyn")));

builder.Services.AddCronlyn(cronlyn =>
{
    cronlyn.UseEntityFrameworkCore<AppDbContext>();
    cronlyn.AddHeartbeatJob(job => job.RunOn("* * * * *"));

    // Agents can read every job, and schedule only the job types listed here.
    cronlyn.AddMcp(mcp => mcp.ExposeJobs("heartbeat"));
});
builder.Services.AddCronlynDashboard();

// The MCP endpoint only accepts authenticated callers. This bearer-token scheme answers 401 until your app issues tokens
// (for example with MapIdentityApi); replace it with your own scheme (JWT bearer, Entra ID...) before you connect an agent.
builder.Services.AddAuthentication().AddBearerToken();
builder.Services.AddAuthorization();

var app = builder.Build();

// Creates the SQLite database with the Cronlyn tables. Switch to EF Core migrations once you add your own entities.
using (var scope = app.Services.CreateScope())
{
    scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.EnsureCreated();
}

// Answers local requests only until you configure cronlyn.Security(...): see the Security page of the docs.
app.MapCronlynDashboard();

app.MapCronlynMcp(); // /cronlyn/mcp

app.Run();
