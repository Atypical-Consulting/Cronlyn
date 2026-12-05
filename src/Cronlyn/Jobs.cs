using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cronlyn;

/// <summary>Marks a class as a Cronlyn job. The name is the job's stable identity in storage, the dashboard, metrics and MCP.</summary>
/// <remarks>The source generator emits an <c>Add&lt;ClassName&gt;Job</c> extension method on <see cref="CronlynBuilder"/> for each marked class.</remarks>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class CronlynJobAttribute(string name) : Attribute
{
    /// <summary>The job's stable name, for example <c>nightly-report</c>.</summary>
    public string Name { get; } = name;
}

/// <summary>A job that needs no input.</summary>
public interface IJob
{
    /// <summary>Runs one attempt. Throwing fails the attempt and hands it to the retry policy.</summary>
    Task ExecuteAsync(JobContext context, CancellationToken cancellationToken);
}

/// <summary>A job that takes a payload.</summary>
public interface IJob<in TPayload>
{
    /// <summary>Runs one attempt with the job's payload. Throwing fails the attempt and hands it to the retry policy.</summary>
    Task ExecuteAsync(TPayload payload, JobContext context, CancellationToken cancellationToken);
}

/// <summary>A job that takes a payload and returns a result, which a later job in a chain can use as its payload.</summary>
public interface IJob<in TPayload, TResult>
{
    /// <summary>Runs one attempt with the job's payload and returns its result, stored as JSON on the execution.</summary>
    Task<TResult> ExecuteAsync(TPayload payload, JobContext context, CancellationToken cancellationToken);
}

/// <summary>Describes the current execution.</summary>
public sealed class JobContext(
    JobId jobId,
    string jobName,
    int attempt,
    string queue,
    IServiceProvider services,
    Func<int, Task>? reportProgress = null)
{
    /// <summary>The id of the running job; the same on every attempt, so usable as a deduplication key.</summary>
    public JobId JobId { get; } = jobId;

    /// <summary>The name from <see cref="CronlynJobAttribute"/>.</summary>
    public string JobName { get; } = jobName;

    /// <summary>1 for the first attempt, 2 for the first retry, and so on. Keeps counting across replays.</summary>
    public int Attempt { get; } = attempt;

    /// <summary>The queue the job runs on.</summary>
    public string Queue { get; } = queue;

    /// <summary>The execution's DI scope.</summary>
    public IServiceProvider Services { get; } = services;

    /// <summary>Shows progress live in the dashboard.</summary>
    public Task ReportProgressAsync(int percent) => reportProgress?.Invoke(percent) ?? Task.CompletedTask;

    /// <summary>The job's tags, set when it was created; read-only.</summary>
    public IReadOnlyDictionary<string, string> Tags { get; internal init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>
    /// What this run did, in a sentence ("Imported 1200 rows, skipped 3"). Saved with the attempt's outcome, whatever it is, redacted and cut to
    /// 1000 characters.
    /// </summary>
    public string? Summary { get; set; }

    internal System.Collections.Concurrent.ConcurrentDictionary<string, double> MetricValues { get; } = new(StringComparer.Ordinal);

    /// <summary>Records a named number for this run's report, saved with the attempt's outcome; at most 20 per attempt.</summary>
    /// <param name="name">1 to 64 letters, digits, '.', '_' or '-'; names starting with "cronlyn." are reserved.</param>
    /// <param name="value">A finite number.</param>
    /// <exception cref="CronlynException"><c>CRN-INVALID-REQUEST</c> for a bad name or value, or a 21st metric.</exception>
    public void SetMetric(string name, double value)
    {
        Engine.RunReport.Validate(JobName, MetricValues, name, value);
        MetricValues[name] = value;
    }
}

/// <summary>The next step of the middleware pipeline (ultimately the job itself).</summary>
[SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix", Justification = "Mirrors ASP.NET Core's RequestDelegate; shipped public API.")]
public delegate Task JobDelegate(JobContext context);

/// <summary>Runs around every execution, inside its DI scope. Not calling <c>next</c> records the execution as <see cref="JobState.Skipped"/>.</summary>
public interface IJobMiddleware
{
    /// <summary>Runs around one execution; call <paramref name="next"/> to continue the pipeline.</summary>
    [SuppressMessage("Naming", "CA1716:Identifiers should not match keywords", Justification = "`next` is the middleware convention of ASP.NET Core; shipped public API.")]
    Task InvokeAsync(JobContext context, JobDelegate next);
}

/// <summary>The id of a job (one execution, with its attempts).</summary>
/// <param name="Value">A version 7 GUID, so ids sort by creation time.</param>
[JsonConverter(typeof(JobIdJsonConverter))]
public readonly record struct JobId(Guid Value) : IParsable<JobId>
{
    internal static JobId New(TimeProvider timeProvider) => new(Guid.CreateVersion7(timeProvider.GetUtcNow()));

    /// <summary>The id as 32 hex digits without hyphens, as shown in the dashboard and MCP.</summary>
    public override string ToString() => Value.ToString("N");

    /// <summary>Parses a job id in any GUID format; throws <see cref="FormatException"/> when <paramref name="s"/> is not one.</summary>
    public static JobId Parse(string s, IFormatProvider? provider = null) => new(Guid.Parse(s, provider));

    /// <summary>Parses a job id in any GUID format; returns false when <paramref name="s"/> is not one.</summary>
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out JobId result)
    {
        var ok = Guid.TryParse(s, provider, out var guid);
        result = new JobId(guid);
        return ok;
    }

    /// <summary>Parses a job id in any GUID format; returns false when <paramref name="s"/> is not one.</summary>
    public static bool TryParse([NotNullWhen(true)] string? s, out JobId result) => TryParse(s, null, out result);
}

internal sealed class JobIdJsonConverter : JsonConverter<JobId>
{
    public override JobId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => JobId.Parse(reader.GetString()!, CultureInfo.InvariantCulture);

    public override void Write(Utf8JsonWriter writer, JobId value, JsonSerializerOptions options)
        => writer.WriteStringValue(value.ToString());
}
