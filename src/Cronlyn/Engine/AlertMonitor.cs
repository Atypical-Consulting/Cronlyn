using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json.Nodes;
using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Cronlyn.Engine;

/// <summary>
/// Opens and recovers alert incidents: <c>Failing</c> right after a node records a dead letter or a success, <c>Slow</c> by a timer on the
/// node that runs the attempt, the two deadline rules every 15 seconds. One message per incident and channel across nodes, agreed through
/// the storage on the incident id.
/// </summary>
internal sealed partial class AlertMonitor(
    CronlynBuilder options,
    JobRegistry registry,
    AlertSender sender,
    SecretRedactor redactor,
    TimeProvider timeProvider,
    IServiceScopeFactory scopes,
    ILogger<AlertMonitor> logger)
{
    internal static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan CounterLifetime = TimeSpan.FromDays(7);
    private int _pending; // slow-timer checks in flight, so a test can wait for them

    internal bool IsBusy => Volatile.Read(ref _pending) > 0 || sender.IsPosting;

    internal AlertSender Sender => sender;

    internal IReadOnlyList<AlertChannel> ChannelsOf(JobDefinition job)
    {
        var names = job.Options.AlertChannels ?? options.Alerts.DefaultChannels;
        return [.. options.Alerts.Channels.Where(c => names.Contains(c.Name, StringComparer.Ordinal))];
    }

    /// <summary>Fails the start when a job names a channel that was never registered.</summary>
    internal static void Validate(CronlynBuilder options)
    {
        var known = options.Alerts.Channels.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var name in options.Alerts.DefaultChannels.Where(n => !known.Contains(n)))
        {
            throw new CronlynException(CronlynErrorCodes.InvalidRequest, $"The default alert channel '{name}' is not registered.", "Register it with alerts.AddSlack, AddTeams or AddWebhook.");
        }

        foreach (var job in options.Jobs)
        {
            foreach (var name in (job.Options.AlertChannels ?? []).Where(n => !known.Contains(n)))
            {
                throw new CronlynException(
                    CronlynErrorCodes.InvalidRequest,
                    $"The job '{job.Name}' alerts the channel '{name}', which is not registered.",
                    "Register the channel in cronlyn.AddAlerts(...), or fix the name in job.AlertChannels.");
            }
        }
    }

    /// <summary>Remembers when each job with a deadline was first registered: the deadlines before it are never judged.</summary>
    internal async Task RegisterAsync(IJobStorage storage, CancellationToken cancellationToken)
    {
        foreach (var job in registry.All.Where(j => j.Options.Deadline is not null))
        {
            if (await storage.GetValueAsync(AlertRules.Scope, AlertRules.RegisteredKey(job.Name), cancellationToken) is null)
            {
                await storage.SetValueAsync(
                    AlertRules.Scope, AlertRules.RegisteredKey(job.Name), timeProvider.GetUtcNow().ToString("O", CultureInfo.InvariantCulture), null, cancellationToken);
            }
        }
    }

    /// <summary>Called by the node that recorded an attempt's outcome, once the storage confirmed it.</summary>
    internal async Task OnOutcomeAsync(IJobStorage storage, JobExecution job, AttemptCompletion completion, CancellationToken cancellationToken)
    {
        if (registry.Find(job.JobName) is not { } definition)
        {
            return;
        }

        var channels = ChannelsOf(definition);
        if (channels.Count == 0)
        {
            return;
        }

        // A released or throttled attempt runs again: its slow incident stays open until the execution really ends.
        if (definition.Options.SlowAfter is not null && completion.Outcome is not (AttemptOutcome.Released or AttemptOutcome.Throttled))
        {
            var took = completion.FinishedAt - (job.StartedAt ?? completion.FinishedAt);
            await RecoverAsync(storage, $"{job.JobName}:slow:{job.Id}", channels, _ => $"The execution {job.Id} of {job.JobName} finished after {AlertRules.Humanize(took)}.", cancellationToken);
        }

        if (completion.NewState == JobState.DeadLettered && await AlertRules.FailingAsync(storage, definition, redactor, cancellationToken) is { } failing)
        {
            await OpenAsync(storage, failing, channels, cancellationToken);
        }
        else if (completion.NewState == JobState.Succeeded)
        {
            var text = $"{job.JobName} recovered: an execution succeeded at {completion.FinishedAt.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC.";
            await RecoverAsync(storage, $"{job.JobName}:failing", channels, _ => text, cancellationToken);
            await RecoverAsync(storage, $"{job.JobName}:deadline", channels, _ => text, cancellationToken);
            await RecoverAsync(storage, $"{job.JobName}:window", channels, _ => text, cancellationToken);
        }
    }

    /// <summary>Arms the slow timer of an attempt that starts on this node; null when its job has no <c>SlowAfter</c> or no channel.</summary>
    internal ITimer? StartSlowTimer(JobExecution job, DateTimeOffset startedAt)
    {
        if (registry.Find(job.JobName) is not { Options.SlowAfter: { } limit } definition || ChannelsOf(definition) is not { Count: > 0 } channels)
        {
            return null;
        }

        var due = startedAt + limit - timeProvider.GetUtcNow();
        return timeProvider.CreateTimer(_ => OpenSlow(job, startedAt, limit, channels), null, due < TimeSpan.Zero ? TimeSpan.Zero : due, Timeout.InfiniteTimeSpan);
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A timer callback must not throw: a failed check is logged, and the health item still shows the slow execution.")]
    private void OpenSlow(JobExecution job, DateTimeOffset startedAt, TimeSpan limit, IReadOnlyList<AlertChannel> channels)
    {
        Interlocked.Increment(ref _pending);
        using (ExecutionContext.SuppressFlow())
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    await OpenAsync(scope.ServiceProvider.GetRequiredService<IJobStorage>(), AlertRules.Slow(job.JobName, job.Id, startedAt, limit), channels, CancellationToken.None);
                }
                catch (Exception exception)
                {
                    LogCheckFailed(logger, redactor.ForLogs(exception), job.JobName);
                }
                finally
                {
                    Interlocked.Decrement(ref _pending);
                }
            });
        }
    }

    /// <summary>The deadline rules, at most every 15 seconds; called by each node's polling cycle.</summary>
    internal async Task CheckAsync(IJobStorage storage, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (now < NextCheckAt)
        {
            return;
        }

        NextCheckAt = now + CheckInterval;
        foreach (var job in registry.All.Where(j => j.Options.Deadline is not null || j.Options.SuccessWindow is not null))
        {
            var channels = ChannelsOf(job);
            if (channels.Count == 0)
            {
                continue;
            }

            if (job.Options.Deadline is not null)
            {
                await OpenOrRecoverAsync(storage, await AlertRules.MissedDeadlineAsync(storage, job, now, cancellationToken), $"{job.Name}:deadline", job.Name, channels, cancellationToken);
            }

            if (job.Options.SuccessWindow is not null)
            {
                await OpenOrRecoverAsync(storage, await AlertRules.NoRecentSuccessAsync(storage, job, now, cancellationToken), $"{job.Name}:window", job.Name, channels, cancellationToken);
            }
        }
    }

    /// <summary>When the next deadline check may run.</summary>
    internal DateTimeOffset NextCheckAt { get; private set; } = DateTimeOffset.MinValue;

    /// <summary>
    /// The next instant after <paramref name="now"/> at which a rule can change its answer (a deadline's grace ends, a success window runs
    /// out, a run becomes slow), no earlier than the next check; null when none is ahead. Lets a test clock stop there instead of every 15 seconds.
    /// </summary>
    internal async Task<DateTimeOffset?> NextDueAsync(IJobStorage storage, DateTimeOffset now, CancellationToken cancellationToken)
    {
        DateTimeOffset? next = null;
        void Consider(DateTimeOffset? due)
        {
            if (due is { } d && d > now && (next is null || d < next))
            {
                next = d;
            }
        }

        foreach (var job in registry.All.Where(j => ChannelsOf(j).Count > 0))
        {
            Consider(job.Options.Deadline?.NextDue(now));
            if (job.Options.SuccessWindow is { } window && (await AlertRules.WindowStartAsync(storage, job.Name, cancellationToken)).Since is { } since)
            {
                Consider(since + window + TimeSpan.FromTicks(1));
            }

            if (job.Options.SlowAfter is { } limit)
            {
                var running = await storage.QueryJobsAsync(new JobQuery { JobName = job.Name, States = [JobState.Running], Limit = 500 }, cancellationToken);
                foreach (var execution in running.Items)
                {
                    Consider(execution.StartedAt + limit);
                }
            }
        }

        return next is { } n && n < NextCheckAt ? NextCheckAt : next;
    }

    private Task OpenOrRecoverAsync(IJobStorage storage, HealthItem? item, string stateKey, string jobName, IReadOnlyList<AlertChannel> channels, CancellationToken cancellationToken)
        => item is not null
            ? OpenAsync(storage, item, channels, cancellationToken)
            : RecoverAsync(storage, stateKey, channels, _ => $"{jobName} recovered.", cancellationToken);

    private async Task OpenAsync(IJobStorage storage, HealthItem item, IReadOnlyList<AlertChannel> channels, CancellationToken cancellationToken)
    {
        // Read before claiming: a problem already open stays one incident, whatever id a node computes for it now.
        if (!string.IsNullOrEmpty(await storage.GetValueAsync(AlertRules.Scope, item.StateKey, cancellationToken)))
        {
            return;
        }

        // The claim is on the state key and its generation (how many times it was closed), not on the incident id: nodes that see a different
        // set of executions at the same moment compute different ids, yet only one of them opens the incident.
        var now = timeProvider.GetUtcNow();
        var generation = await storage.IncrementCounterAsync(GenerationKey(item.StateKey), 0, now + CounterLifetime, cancellationToken);
        if (await storage.IncrementCounterAsync($"alert:{item.StateKey}:opened:{generation}", 1, now + CounterLifetime, cancellationToken) != 1)
        {
            return;
        }

        var state = new JsonObject
        {
            ["id"] = item.IncidentId,
            ["kind"] = item.Kind.ToString(),
            ["jobName"] = item.JobName,
            ["jobId"] = item.JobId?.ToString(),
            ["openedAt"] = now.ToString("O", CultureInfo.InvariantCulture),
        };
        await storage.SetValueAsync(AlertRules.Scope, item.StateKey, state.ToJsonString(), null, cancellationToken);
        foreach (var channel in channels)
        {
            sender.Deliver(channel, new AlertMessage("opened", item.IncidentId, item.Kind, item.JobName, item.JobId, now, null, item.Message));
        }
    }

    private async Task RecoverAsync(IJobStorage storage, string stateKey, IReadOnlyList<AlertChannel> channels, Func<JsonObject, string> text, CancellationToken cancellationToken)
    {
        if (await storage.GetValueAsync(AlertRules.Scope, stateKey, cancellationToken) is not { Length: > 0 } stored || JsonNode.Parse(stored) is not JsonObject state)
        {
            return;
        }

        var id = (string)state["id"]!;
        var now = timeProvider.GetUtcNow();
        var generation = await storage.IncrementCounterAsync(GenerationKey(stateKey), 0, now + CounterLifetime, cancellationToken);
        if (await storage.IncrementCounterAsync($"alert:{stateKey}:recovered:{generation}", 1, now + CounterLifetime, cancellationToken) != 1)
        {
            return;
        }

        // The next generation first, then the state: a node that opens in between still sees the incident open and stays quiet.
        await storage.IncrementCounterAsync(GenerationKey(stateKey), 1, now + CounterLifetime, cancellationToken);
        await storage.SetValueAsync(AlertRules.Scope, stateKey, "", null, cancellationToken); // empty: closed (the value store has no delete)
        var kind = Enum.TryParse<HealthItemKind>((string?)state["kind"], out var parsed) ? parsed : (HealthItemKind?)null;
        var openedAt = DateTimeOffset.TryParse((string?)state["openedAt"], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var opened) ? opened : (DateTimeOffset?)null;
        var jobId = JobId.TryParse((string?)state["jobId"], out var parsedId) ? parsedId : (JobId?)null;
        foreach (var channel in channels)
        {
            sender.Deliver(channel, new AlertMessage("recovered", id, kind, (string?)state["jobName"], jobId, openedAt, now, text(state)));
        }
    }

    private static string GenerationKey(string stateKey) => $"alert:{stateKey}:generation";

    [LoggerMessage(EventName = "AlertCheckFailed", Level = LogLevel.Warning, Message = "Cronlyn could not check the alerts of {JobName}.")]
    private static partial void LogCheckFailed(ILogger logger, Exception exception, string jobName);
}
