using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;
using System.Text.Json.Nodes;
using Cronlyn.Storage;
using Microsoft.Extensions.Logging;

namespace Cronlyn.Specs.Steps.Core;

/// <summary>Scenario state shared by the CORE binding classes (Reqnroll creates one per scenario and disposes it).</summary>
public sealed class CoreState : IDisposable
{
    public DateOnly Day { get; set; }
    public TimeOnly DownFrom { get; set; }
    public TimeOnly DownTo { get; set; }
    public int ExecutionsBefore { get; set; }
    public JobId FirstJobId { get; set; }
    public JobId ShortJobId { get; set; }
    public JobId LongJobId { get; set; }
    public TestRun? Run { get; set; }
    public TestRun? LongRun { get; set; }
    public Type? ExpectedException { get; set; }
    public DateTimeOffset ShutdownStartedAt { get; set; }
    public DateTimeOffset OccurrenceDue { get; set; }
    public Task? StopTask { get; set; }
    public DateTimeOffset CancelledAt { get; set; }
    public OverlapPolicy? OverlapPolicy { get; set; }
    public bool QueueHeld { get; set; }
    public Dictionary<string, JobId> Jobs { get; } = [];

    public ConcurrentQueue<Activity> Activities { get; } = new();
    public ConcurrentQueue<(string Instrument, Dictionary<string, object?> Tags, double Value)> Measurements { get; } = new();
    public CapturingLoggerProvider Logs { get; } = new();

    private ActivityListener? _activityListener;
    private MeterListener? _meterListener;

    public void ListenToActivities()
    {
        _activityListener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == CronlynTelemetry.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = Activities.Enqueue,
        };
        ActivitySource.AddActivityListener(_activityListener);
    }

    public MeterListener ListenToMetrics()
    {
        _meterListener = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == CronlynTelemetry.MeterName)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            },
        };
        _meterListener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Record(instrument, value, tags));
        _meterListener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Record(instrument, value, tags));
        _meterListener.Start();
        return _meterListener;
    }

    private void Record(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var copy = new Dictionary<string, object?>();
        foreach (var tag in tags)
        {
            copy[tag.Key] = tag.Value;
        }

        Measurements.Enqueue((instrument.Name, copy, value));
    }

    public void Dispose()
    {
        _activityListener?.Dispose();
        _meterListener?.Dispose();
    }
}

/// <summary>A chain parent: runs like <see cref="TestJob"/> and returns an output for the next step.</summary>
public sealed class ParentTestJob(TestJobRegistry registry, TestNodeInfo node, TimeProvider time) : IJob<JsonObject?, JsonObject?>
{
    public async Task<JsonObject?> ExecuteAsync(JsonObject? payload, JobContext context, CancellationToken cancellationToken)
    {
        await new TestJob(registry, node, time).ExecuteAsync(payload, context, cancellationToken);
        return new JsonObject { ["from"] = context.JobName, ["items"] = 3, ["input"] = payload?.DeepClone() };
    }
}

/// <summary>A job that takes no payload (<see cref="IJob"/>), recorded like <see cref="TestJob"/> under its registered name.</summary>
public sealed class NoPayloadTestJob(TestJobRegistry registry, TestNodeInfo node, TimeProvider time) : IJob
{
    public Task ExecuteAsync(JobContext context, CancellationToken cancellationToken)
        => new TestJob(registry, node, time).ExecuteAsync(null, context, cancellationToken);
}

/// <summary>A chain child: a distinct type, because chains name steps by job type.</summary>
public sealed class ChildTestJob(TestJobRegistry registry, TestNodeInfo node, TimeProvider time) : IJob<JsonObject?>
{
    public Task ExecuteAsync(JsonObject? payload, JobContext context, CancellationToken cancellationToken)
        => new TestJob(registry, node, time).ExecuteAsync(payload, context, cancellationToken);
}

public sealed class CompensationTestJob(TestJobRegistry registry, TestNodeInfo node, TimeProvider time) : IJob<JsonObject?>
{
    public Task ExecuteAsync(JsonObject? payload, JobContext context, CancellationToken cancellationToken)
        => new TestJob(registry, node, time).ExecuteAsync(payload, context, cancellationToken);
}

public interface IEmailSender
{
    Task SendWelcomeAsync(int userId, CancellationToken cancellationToken);
}

public sealed class FakeEmailSender : IEmailSender, IDisposable
{
    public bool Disposed { get; private set; }

    public Task SendWelcomeAsync(int userId, CancellationToken cancellationToken) => Task.CompletedTask;

    public void Dispose() => Disposed = true;
}

/// <summary>The instances each execution received, and whether its execution had ended when they were disposed.</summary>
public sealed class EmailSenderLog
{
    public ConcurrentQueue<FakeEmailSender> Used { get; } = new();
}

public sealed class EmailTestJob(IEmailSender sender, EmailSenderLog log) : IJob<JsonObject?>
{
    public async Task ExecuteAsync(JsonObject? payload, JobContext context, CancellationToken cancellationToken)
    {
        ((FakeEmailSender)sender).Disposed.ShouldBeFalse();
        log.Used.Enqueue((FakeEmailSender)sender);
        await sender.SendWelcomeAsync(42, cancellationToken);
    }
}

public sealed class MiddlewareLog
{
    public ConcurrentQueue<string> Entries { get; } = new();
}

public sealed class RecordingMiddleware(MiddlewareLog log) : IJobMiddleware
{
    public async Task InvokeAsync(JobContext context, JobDelegate next)
    {
        log.Entries.Enqueue($"before {context.JobName} {context.JobId} attempt {context.Attempt}");
        await next(context);
        log.Entries.Enqueue($"after {context.JobName} {context.JobId} attempt {context.Attempt}");
    }
}

public sealed class SkippingMiddleware : IJobMiddleware
{
    public Task InvokeAsync(JobContext context, JobDelegate next) => Task.CompletedTask;
}

public sealed record CapturedLog(string Category, string Message, IReadOnlyDictionary<string, object?> Scope, string? Exception = null);

/// <summary>Captures log lines with the properties of their scopes, as a real logging provider would see them.</summary>
public sealed class CapturingLoggerProvider : ILoggerProvider, ISupportExternalScope
{
    private IExternalScopeProvider? _scopes;

    public ConcurrentQueue<CapturedLog> Entries { get; } = new();

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;

    public void Dispose()
    {
    }

    private sealed class Logger(CapturingLoggerProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => provider._scopes?.Push(state);

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var scope = new Dictionary<string, object?>();
            provider._scopes?.ForEachScope((value, properties) =>
            {
                if (value is IEnumerable<KeyValuePair<string, object?>> pairs)
                {
                    foreach (var (key, item) in pairs)
                    {
                        properties[key] = item;
                    }
                }
            }, scope);
            provider.Entries.Enqueue(new CapturedLog(category, formatter(state, exception), scope, exception?.ToString()));
        }
    }
}

/// <summary>
/// Scenario state of the retry policy provider, a singleton on every node: what <see cref="TestRetryPolicyProvider"/> answers per job, what it
/// was asked, and the log lines of the nodes.
/// </summary>
public sealed class RetryPolicyProbe
{
    /// <summary>Per job name, the provider's answer: a policy, <see langword="null"/>, or an exception to throw.</summary>
    public ConcurrentDictionary<string, Func<RetryPolicy?>> Answers { get; } = new(StringComparer.Ordinal);

    public ConcurrentQueue<RetryPolicyContext> Asked { get; } = new();

    public LogCapture Logs { get; } = new();

    public bool Registered { get; set; }
}

/// <summary>An <see cref="IRetryPolicyProvider"/> that answers what <see cref="RetryPolicyProbe.Answers"/> holds for the job, and records each question.</summary>
public sealed class TestRetryPolicyProvider(RetryPolicyProbe probe) : IRetryPolicyProvider
{
    public ValueTask<RetryPolicy?> GetPolicyAsync(RetryPolicyContext context, CancellationToken cancellationToken)
    {
        probe.Asked.Enqueue(context);
        return ValueTask.FromResult(probe.Answers.TryGetValue(context.JobName, out var answer) ? answer() : null);
    }
}

/// <summary>A storage whose <see cref="IJobStorage.PingAsync"/> fails like an unreachable database; everything else goes to the inner storage.</summary>
public class UnreachableStorage : DispatchProxy
{
    private IJobStorage _inner = null!;

    internal static IJobStorage Wrap(IJobStorage inner)
    {
        var proxy = Create<IJobStorage, UnreachableStorage>();
        ((UnreachableStorage)(object)proxy)._inner = inner;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        => targetMethod!.Name == nameof(IJobStorage.PingAsync)
            ? Task.FromException(new IOException("Connection refused (simulated storage outage)."))
            : targetMethod.Invoke(_inner, args);
}
