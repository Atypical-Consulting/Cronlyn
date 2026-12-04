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
builder.Services.AddAuthorization();

var app = builder.Build();

// Creates the SQLite database with the Cronlyn tables. Switch to EF Core migrations once you add your own entities.
using (var scope = app.Services.CreateScope())
{
    scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.EnsureCreated();
}

// Answers local requests only until you set AdminPolicy or ViewerPolicy.
app.MapCronlynDashboard();

// Always requires an authenticated caller: add your authentication scheme (for example JWT bearer) before you connect an agent.
app.MapCronlynMcp();

app.Run();
