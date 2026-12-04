using System.Text.Json;

namespace Cronlyn.Demo.Demos;

// Shows: IJobMiddleware. TenantMiddleware runs around "tenant-report": it reads the tenant and correlation id from the stored payload,
// puts them in a scoped TenantContext the job uses, and opens a log scope with both. A suspended tenant's job is not run: the
// middleware does not call next(), and the execution is recorded as Skipped.
// Visible: /cronlyn/jobs/tenant-report (Succeeded for acme and globex, Skipped for initech) and the logs of an execution.

public sealed record TenantReportPayload(string TenantId, string CorrelationId);

/// <summary>Scoped: set by the middleware, read by the job, in the same execution scope.</summary>
public sealed class TenantContext
{
    public string? TenantId { get; set; }
}

public sealed class TenantMiddleware(IJobScheduler jobs, TenantContext tenant, ILogger<TenantMiddleware> logger) : IJobMiddleware
{
    private static readonly HashSet<string> Suspended = ["initech"];

    public async Task InvokeAsync(JobContext context, JobDelegate next)
    {
        if (context.JobName != "tenant-report")
        {
            await next(context);
            return;
        }

        var job = await jobs.GetJobAsync(context.JobId);
        using var payload = JsonDocument.Parse(job?.Payload ?? "{}");
        var tenantId = Property(payload.RootElement, "tenantId");
        var correlationId = Property(payload.RootElement, "correlationId");
        using (logger.BeginScope(new Dictionary<string, object?> { ["TenantId"] = tenantId, ["CorrelationId"] = correlationId }))
        {
            if (tenantId is null || Suspended.Contains(tenantId))
            {
                logger.LogWarning("Tenant {TenantId} is suspended: skipping", tenantId);
                return; // next() not called: the execution is recorded as Skipped.
            }

            tenant.TenantId = tenantId;
            await next(context);
        }
    }

    private static string? Property(JsonElement element, string name)
        => element.EnumerateObject().FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Value is { ValueKind: JsonValueKind.String } value
            ? value.GetString()
            : null;
}

[CronlynJob("tenant-report")]
public sealed class TenantReport(TenantContext tenant, ILogger<TenantReport> logger) : IJob<TenantReportPayload>
{
    public async Task ExecuteAsync(TenantReportPayload payload, JobContext context, CancellationToken cancellationToken)
    {
        logger.LogInformation("Building the usage report of tenant {Tenant}", tenant.TenantId);
        await Task.Delay(500, cancellationToken);
    }
}

public sealed class MiddlewareDemo : IDemo
{
    public DemoInfo Info { get; } = new(
        "Middleware",
        "cronlyn.UseMiddleware<TenantMiddleware>(): tenant and correlation id from the payload into a scoped service and the log scope. The suspended tenant initech is skipped.",
        "tenant-report: Succeeded for acme and globex, Skipped for initech.",
        "tenant-report");

    public void Register(CronlynBuilder cronlyn)
    {
        cronlyn.Services.AddScoped<TenantContext>();
        cronlyn.UseMiddleware<TenantMiddleware>();
        cronlyn.AddTenantReportJob();
    }

    public async Task RunAsync(DemoRound round, CancellationToken cancellationToken)
    {
        foreach (var tenant in new[] { "acme", "globex", "initech" })
        {
            await round.Jobs.EnqueueAsync<TenantReport>(new TenantReportPayload(tenant, $"req-{Guid.NewGuid().ToString("N")[..8]}"), cancellationToken: cancellationToken);
        }
    }
}
