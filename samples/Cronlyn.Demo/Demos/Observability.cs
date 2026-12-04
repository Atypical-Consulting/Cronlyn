using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Cronlyn.Demo.Demos;

// Shows: Cronlyn's built-in telemetry, the ActivitySource and Meter named "Cronlyn", through OpenTelemetry, plus the health check.
// - With OTEL_EXPORTER_OTLP_ENDPOINT set (for example the .NET Aspire dashboard, Jaeger, Grafana), traces and metrics go there over OTLP.
// - Otherwise metrics go to the console every 60 seconds (Telemetry:ConsoleMetrics), and traces too if Telemetry:ConsoleTraces is true.
// - GET /health runs the cronlyn-storage health check.
// Visible: the console (or your OTLP backend); http://localhost:5080/health.

public sealed class ObservabilityDemo(IConfiguration configuration) : IDemo
{
    public DemoInfo Info { get; } = new(
        "Traces, metrics and health checks",
        "OpenTelemetry with AddSource(\"Cronlyn\") and AddMeter(\"Cronlyn\"): cronlyn.jobs.executed, cronlyn.jobs.failed, cronlyn.jobs.duration, cronlyn.queue.depth, one span per execution and GenAI spans for LLM calls. Health check cronlyn-storage at /health.",
        "The console (metrics every 60 s) or your OTLP backend if OTEL_EXPORTER_OTLP_ENDPOINT is set; /health.");

    public void Register(CronlynBuilder cronlyn)
    {
        var otlp = !string.IsNullOrWhiteSpace(configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]);
        cronlyn.Services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService("cronlyn-demo"))
            .WithTracing(tracing =>
            {
                tracing.AddSource("Cronlyn");
                if (otlp)
                {
                    tracing.AddOtlpExporter();
                }
                else if (configuration.GetValue<bool>("Telemetry:ConsoleTraces"))
                {
                    tracing.AddConsoleExporter();
                }
            })
            .WithMetrics(metrics =>
            {
                metrics.AddMeter("Cronlyn");
                if (otlp)
                {
                    metrics.AddOtlpExporter();
                }
                else if (configuration.GetValue("Telemetry:ConsoleMetrics", true))
                {
                    metrics.AddConsoleExporter((_, reader) => reader.PeriodicExportingMetricReaderOptions.ExportIntervalMilliseconds = 60_000);
                }
            });

        cronlyn.Services.AddHealthChecks().AddCronlyn();
    }

    public void Map(WebApplication app) => app.MapHealthChecks("/health");
}
