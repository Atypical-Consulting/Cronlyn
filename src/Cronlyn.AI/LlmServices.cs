using System.Globalization;
using System.Text;
using System.Text.Json;
using Cronlyn.Engine;
using Cronlyn.Storage;
using Cronos;
using Microsoft.Extensions.AI;

namespace Cronlyn.AI;

/// <summary>An LLM writes the summary, probable cause and fixes from the rule-based facts (secrets redacted). Without a model, or if the call fails, the rules' explanation stands.</summary>
internal sealed class LlmFailureExplainer(IFailureExplainer rules, SecretRedactor redactor, CronlynAIBuilder ai, IServiceProvider services) : IFailureExplainer
{
    private const string Instructions =
        "You diagnose failed background jobs. From the facts below, answer with JSON: summary (one or two sentences), probableCause, " +
        "suggestedFixes (short imperative sentences). Cite the attempts (#n) and log lines ([n]) your answer is based on.";

    public async Task<FailureExplanation> ExplainAsync(JobId jobId, CancellationToken cancellationToken = default)
    {
        var facts = await rules.ExplainAsync(jobId, cancellationToken);
        if (!ai.Models.TryGetValue("default", out var model) || LlmRuntime.ResolveClient(services, model) is not { } client)
        {
            return facts;
        }

        try
        {
            var response = await LlmCalls.GetResponseAsync(
                client,
                model,
                [new(ChatRole.System, Instructions), new(ChatRole.User, Describe(facts))],
                new ChatOptions { ResponseFormat = ChatResponseFormat.ForJsonSchema<WrittenExplanation>(JsonSerializerOptions.Web) },
                ai.RecordContent,
                jobId,
                redactor,
                cancellationToken);
            if (JsonSerializer.Deserialize<WrittenExplanation>(response.Text, JsonSerializerOptions.Web) is { Summary.Length: > 0, ProbableCause.Length: > 0 } written)
            {
                return facts with
                {
                    Summary = written.Summary,
                    ProbableCause = written.ProbableCause,
                    SuggestedFixes = written.SuggestedFixes ?? [],
                    WrittenByModel = true,
                };
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A diagnosis must not fail because the model did: the rules' explanation stands.
        }

        return facts;
    }

    /// <summary>The facts sent to the model. Log lines come redacted from the rules; exception messages are redacted here.</summary>
    private string Describe(FailureExplanation facts)
    {
        var text = new StringBuilder();
        text.AppendLine(CultureInfo.InvariantCulture, $"Rule-based summary: {facts.Summary}");
        text.AppendLine(CultureInfo.InvariantCulture, $"Rule-based probable cause: {facts.ProbableCause}");
        text.AppendLine(CultureInfo.InvariantCulture, $"First failure: {facts.FirstFailureAt:O}; last failure: {facts.LastFailureAt:O}");
        text.AppendLine("Errors by type:");
        foreach (var group in facts.ErrorGroups)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"- {group.ExceptionType} x{group.Count}: {Redact(group.SampleMessage)}");
        }

        text.AppendLine("Attempts:");
        foreach (var attempt in facts.Attempts)
        {
            text.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"#{attempt.Number} {attempt.Outcome} at {attempt.FinishedAt:O}: {attempt.ExceptionType} {Redact(attempt.ExceptionMessage)} {attempt.ErrorCode}").TrimEnd());
        }

        text.AppendLine("Log lines:");
        for (var i = 0; i < facts.LogLines.Count; i++)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"[{i}] {redactor.Redact(facts.LogLines[i])}");
        }

        return text.ToString();
    }

    private string Redact(string? text) => text is null ? "" : redactor.Redact(text);

    private sealed record WrittenExplanation(string Summary, string ProbableCause, string[]? SuggestedFixes);
}

/// <summary>The local rules first; a phrase they do not recognize goes to the <c>default</c> model. The result is checked like any cron.</summary>
internal sealed class LlmScheduleParser(
    RuleBasedScheduleParser rules, IChatClient client, LlmModelOptions model, bool recordContent, TimeProvider time, SecretRedactor redactor) : IScheduleParser
{
    private const string Instructions =
        "Convert the schedule to a cron expression (5 fields: minute hour day-of-month month day-of-week) and an IANA time zone " +
        "(UTC when none is named). Answer with JSON: cron, timeZone.";

    public async Task<ScheduleParseResult> ParseAsync(string text, CancellationToken cancellationToken = default)
    {
        try
        {
            return await rules.ParseAsync(text, cancellationToken);
        }
        catch (CronlynException unrecognized) when (unrecognized.Code == CronlynErrorCodes.ScheduleUnrecognized)
        {
            var response = await LlmCalls.GetResponseAsync(
                client,
                model,
                [new(ChatRole.System, Instructions), new(ChatRole.User, text)],
                new ChatOptions { ResponseFormat = ChatResponseFormat.ForJsonSchema<WrittenSchedule>(JsonSerializerOptions.Web) },
                recordContent,
                null,
                redactor,
                cancellationToken);
            if (Build(response.Text) is not { } result)
            {
                throw;
            }

            return result;
        }
    }

    /// <summary>The model's answer, checked: a valid cron and a known time zone, with the next 5 occurrences in that zone. Null otherwise.</summary>
    private ScheduleParseResult? Build(string answer)
    {
        try
        {
            if (JsonSerializer.Deserialize<WrittenSchedule>(answer, JsonSerializerOptions.Web) is not { Cron.Length: > 0 } schedule)
            {
                return null;
            }

            var timeZone = string.IsNullOrWhiteSpace(schedule.TimeZone) ? "UTC" : schedule.TimeZone;
            var zone = TimeZoneInfo.FindSystemTimeZoneById(timeZone);
            var fields = schedule.Cron.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
            var cron = CronExpression.Parse(schedule.Cron, fields == 6 ? CronFormat.IncludeSeconds : CronFormat.Standard);
            var occurrences = new List<DateTimeOffset>();
            var from = time.GetUtcNow();
            while (occurrences.Count < 5 && cron.GetNextOccurrence(from, zone) is { } next)
            {
                occurrences.Add(next);
                from = next;
            }

            return new ScheduleParseResult(schedule.Cron, timeZone, occurrences)
            {
                Schedule = new RecurringSchedule { Cron = schedule.Cron, TimeZone = timeZone == "UTC" ? null : timeZone },
            };
        }
        catch (Exception exception) when (exception is JsonException or CronFormatException or TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return null;
        }
    }

    public string Describe(string cron) => rules.Describe(cron);

    public string Describe(RecurringSchedule schedule) => rules.Describe(schedule);

    private sealed record WrittenSchedule(string Cron, string? TimeZone);
}

/// <summary>Holds the jobs of a queue that have not started once its estimated cost since 00:00 UTC reaches the limit; running jobs finish.</summary>
internal sealed class CostLimitMiddleware(CronlynAIBuilder ai, IJobStorage storage, TimeProvider time) : IJobMiddleware
{
    public async Task InvokeAsync(JobContext context, JobDelegate next)
    {
        if (ai.CostLimits.FirstOrDefault(l => l.Queue == context.Queue) is { } limit)
        {
            var day = LlmRuntime.UtcDay(time.GetUtcNow());
            var spent = await storage.IncrementCounterAsync(LlmRuntime.CostKey(context.Queue, day), 0, day.AddDays(2));
            if (spent >= LlmRuntime.ToMicros(limit.PerUtcDay))
            {
                throw new JobThrottledException(day.AddDays(1), $"Queue '{context.Queue}' reached its daily cost limit of {limit.PerUtcDay} {limit.Currency}.")
                {
                    Reason = LlmRuntime.CostLimitReason,
                };
            }
        }

        await next(context);
    }
}

/// <summary>A job type allowed as a tool: its JSON schema is the payload's; calling it enqueues the job and returns the job id.</summary>
internal sealed class JobFunction<TJob>(IJobScheduler jobs, JobDefinition job, string description) : AIFunction
    where TJob : class
{
    private static readonly JsonElement NoPayloadSchema = JsonElement.Parse("""{"type":"object","properties":{}}""");

    public override string Name => job.Name;

    public override string Description => description;

    public override JsonElement JsonSchema { get; } = job.PayloadType is { } payloadType
        ? AIJsonUtilities.CreateJsonSchema(payloadType, serializerOptions: job.PayloadTypeInfo!.Options)
        : NoPayloadSchema;

    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        if (job.PayloadTypeInfo is not { } payloadTypeInfo)
        {
            return (await jobs.EnqueueAsync(job.Name, null, null, cancellationToken)).ToString();
        }

        var json = JsonSerializer.SerializeToElement(new Dictionary<string, object?>(arguments, StringComparer.Ordinal), AIJsonUtilities.DefaultOptions);
        var payload = json.Deserialize(payloadTypeInfo) ?? throw new ArgumentException($"The arguments are not a valid payload for '{job.Name}'.", nameof(arguments));
        return (await jobs.EnqueueAsync<TJob>(payload, null, cancellationToken)).ToString();
    }
}
