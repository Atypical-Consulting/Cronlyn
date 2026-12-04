using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cronlyn;

/// <summary>Marks a class as a Cronlyn job. The name is the job's stable identity in storage, the dashboard, metrics and MCP.</summary>
/// <remarks>The source generator emits an <c>Add&lt;ClassName&gt;Job</c> extension method on <see cref="CronlynBuilder"/> for each marked class.</remarks>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class CronlynJobAttribute(string name) : Attribute
{
    public string Name { get; } = name;
}

/// <summary>A job that needs no input.</summary>
public interface IJob
{
    Task ExecuteAsync(JobContext context, CancellationToken cancellationToken);
}

/// <summary>A job that takes a payload.</summary>
public interface IJob<in TPayload>
{
    Task ExecuteAsync(TPayload payload, JobContext context, CancellationToken cancellationToken);
}

/// <summary>A job that takes a payload and returns a result, which a later job in a chain can use as its payload.</summary>
public interface IJob<in TPayload, TResult>
{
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
    public JobId JobId { get; } = jobId;

    /// <summary>The name from <see cref="CronlynJobAttribute"/>.</summary>
    public string JobName { get; } = jobName;

    /// <summary>1 for the first attempt, 2 for the first retry, and so on. Keeps counting across replays.</summary>
    public int Attempt { get; } = attempt;

    public string Queue { get; } = queue;

    /// <summary>The execution's DI scope.</summary>
    public IServiceProvider Services { get; } = services;

    /// <summary>Shows progress live in the dashboard.</summary>
    public Task ReportProgressAsync(int percent) => reportProgress?.Invoke(percent) ?? Task.CompletedTask;
}

/// <summary>The next step of the middleware pipeline (ultimately the job itself).</summary>
public delegate Task JobDelegate(JobContext context);

/// <summary>Runs around every execution, inside its DI scope. Not calling <c>next</c> records the execution as <see cref="JobState.Skipped"/>.</summary>
public interface IJobMiddleware
{
    Task InvokeAsync(JobContext context, JobDelegate next);
}

/// <summary>The id of a job (one execution, with its attempts).</summary>
[JsonConverter(typeof(JobIdJsonConverter))]
public readonly record struct JobId(Guid Value) : IParsable<JobId>
{
    internal static JobId New(TimeProvider timeProvider) => new(Guid.CreateVersion7(timeProvider.GetUtcNow()));

    public override string ToString() => Value.ToString("N");

    public static JobId Parse(string s, IFormatProvider? provider = null) => new(Guid.Parse(s, provider));

    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out JobId result)
    {
        var ok = Guid.TryParse(s, provider, out var guid);
        result = new JobId(guid);
        return ok;
    }

    public static bool TryParse([NotNullWhen(true)] string? s, out JobId result) => TryParse(s, null, out result);
}

internal sealed class JobIdJsonConverter : JsonConverter<JobId>
{
    public override JobId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => JobId.Parse(reader.GetString()!);

    public override void Write(Utf8JsonWriter writer, JobId value, JsonSerializerOptions options)
        => writer.WriteStringValue(value.ToString());
}
