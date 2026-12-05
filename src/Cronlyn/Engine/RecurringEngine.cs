using System.Globalization;
using System.Text.Json;
using Cronlyn.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Cronlyn.Engine;

/// <summary>A recurring job declared in code or configuration, validated at startup.</summary>
internal sealed record Declaration(string Name, string JobName, RecurringSchedule Schedule, string? Payload, RecurringJobSource Source);

/// <summary>A holiday provider failed; the recurring job it blocks is pushed 1 minute on, a one-off enqueue gets the inner exception.</summary>
internal sealed class HolidayProviderException(string calendar, Exception inner)
    : Exception($"The holiday provider of calendar '{calendar}' failed: {inner.Message}", inner);

/// <summary>
/// Recurring jobs on a node: startup validation and seeding, the due loop (claim each occurrence, then build and insert it), calendars,
/// previews and cursor rules. Shared by <see cref="CronlynHostedService"/> and <see cref="JobScheduler"/>.
/// </summary>
internal sealed partial class RecurringEngine(
    JobRegistry registry, CronlynBuilder options, TimeProvider timeProvider, IServiceProvider services, Throughput throughput, ILogger<RecurringEngine> logger)
{
    /// <summary>A pending marker older than this is taken over by another node; a stuck recurring job is pushed this far on.</summary>
    internal static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(1);

    private const int MaxDuePerCycle = 1000;
    private const int MaxOccurrencesPerCycle = 1000;
    private const int MaxPreviewSteps = 10_000;
    private static readonly JobState[] FinalStates = [JobState.Succeeded, JobState.Skipped, JobState.Expired, JobState.Cancelled, JobState.DeadLettered];

    private IReadOnlyList<Declaration>? _declarations;

    // ---------------------------------------------------------------- calendars and occurrences

    /// <summary>The calendars of an execution: the job type's, plus those a recurring schedule or one call names. Throws <see cref="UnknownCalendarException"/>.</summary>
    public CalendarSet CalendarsOf(JobDefinition? job, string? timeZone, string? skipOn, string? postponeOn)
    {
        var skip = new List<CalendarDefinition>();
        if (job is not null)
        {
            if (!job.Options.SkipDates.IsEmpty)
            {
                skip.Add(job.Options.SkipDates);
            }

            skip.AddRange(Calendars.Find(options, job.Options.SkipCalendars));
        }

        skip.AddRange(Calendars.Find(options, [skipOn]));
        var postpone = Calendars.Find(options, [.. job?.Options.PostponeCalendars ?? [], postponeOn]);
        return new CalendarSet(skip, postpone, CronSchedule.FindZone(timeZone));
    }

    /// <summary>A holiday cache whose provider failures surface as <see cref="HolidayProviderException"/>.</summary>
    public HolidayCache NewHolidayCache() => new(services);

    /// <summary>What the calendars do to a due time; for a recurring occurrence, a postponement that would reach the next allowed occurrence is a skip (no pile-up).</summary>
    public static async ValueTask<CalendarOutcome> EvaluateAsync(
        CalendarSet calendars, DateTimeOffset due, HolidayCache cache, string? recurringJobName, RecurringSchedule? schedule, CancellationToken cancellationToken)
    {
        CalendarOutcome outcome;
        try
        {
            outcome = await Calendars.EvaluateAsync(calendars, due, cache, cancellationToken);
            if (outcome.IsPostponed && recurringJobName is not null && schedule is not null
                && await NextAllowedAsync(recurringJobName, schedule, calendars, due, cache, cancellationToken) is { } next && outcome.DueAt >= next)
            {
                outcome = new CalendarOutcome(due, SkipReason: outcome.PostponeReason);
            }
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or HolidayProviderException or UnknownCalendarException))
        {
            throw new HolidayProviderException(calendars.Skip.Concat(calendars.Postpone).FirstOrDefault(c => c.Providers.Count > 0)?.Name ?? "?", exception);
        }

        return outcome;
    }

    /// <summary>The first occurrence after <paramref name="after"/> that no calendar blocks, or null when none comes within 366 days.</summary>
    private static async ValueTask<DateTimeOffset?> NextAllowedAsync(
        string name, RecurringSchedule schedule, CalendarSet calendars, DateTimeOffset after, HolidayCache cache, CancellationToken cancellationToken)
    {
        var limit = after.AddDays(Calendars.MaxPostponeDays);
        var steps = 0;
        for (var next = ScheduleMath.Next(name, schedule, after); next is { } at && at <= limit && steps++ < MaxPreviewSteps; next = ScheduleMath.Next(name, schedule, at))
        {
            if (!await Calendars.IsBlockedAsync(calendars, at, cache, cancellationToken))
            {
                return at;
            }
        }

        return null;
    }

    /// <summary>Applies a calendar outcome to a job to insert: skipped with its reason, or due later with where it was postponed from.</summary>
    public NewJob Apply(NewJob job, CalendarOutcome outcome, string? skipOn = null, string? postponeOn = null)
    {
        var metadata = new Dictionary<string, string>(job.Metadata, StringComparer.Ordinal);
        if (skipOn is not null)
        {
            metadata[Calendars.SkipOnKey] = skipOn;
        }

        if (postponeOn is not null)
        {
            metadata[Calendars.PostponeOnKey] = postponeOn;
        }

        if (outcome.SkipReason is { } reason)
        {
            metadata[Calendars.SkipReasonKey] = reason;
            return job with { State = JobState.Skipped, Metadata = metadata };
        }

        if (outcome.IsPostponed)
        {
            metadata[Calendars.PostponedFromKey] = job.DueAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
            metadata[Calendars.PostponeReasonKey] = outcome.PostponeReason!;
            var shift = outcome.DueAt - job.DueAt;
            return job with
            {
                DueAt = outcome.DueAt,
                State = outcome.DueAt > timeProvider.GetUtcNow() ? JobState.Scheduled : job.State,
                ExpiresAt = job.ExpiresAt + shift,
                Metadata = metadata,
            };
        }

        return job with { Metadata = metadata };
    }

    /// <summary>
    /// One occurrence of a recurring job, keyed by its occurrence (created once, by a node or a backfill), due at the occurrence (or at once if
    /// it is past), with the calendar outcome applied. <paramref name="pending"/> clears the claim's marker in the same insert.
    /// </summary>
    public NewJob CreateOccurrence(JobDefinition job, RecurringJob recurring, DateTimeOffset occurrence, OverlapPolicy? overlap, CalendarOutcome outcome, bool pending)
    {
        var created = JobScheduler.CreateJob(job, recurring.Payload, null, options, timeProvider, occurrence) with
        {
            OccurrenceKey = ScheduleMath.OccurrenceKey(recurring.Name, occurrence),
            RecurringJobName = recurring.Name,
            Overlap = overlap,
            PendingOccurrenceOf = pending ? recurring.Name : null,
        };
        return Apply(created, outcome, recurring.Schedule.SkipOn, recurring.Schedule.PostponeOn);
    }

    /// <summary>The due time of a retry, moved out of the times the execution's calendars block.</summary>
    public async Task<DateTimeOffset> RetryAtAsync(JobDefinition job, JobExecution execution, DateTimeOffset retryAt, CancellationToken cancellationToken)
    {
        try
        {
            var calendars = CalendarsOf(
                job, null, execution.Metadata.GetValueOrDefault(Calendars.SkipOnKey), execution.Metadata.GetValueOrDefault(Calendars.PostponeOnKey));
            return calendars.IsEmpty ? retryAt : await Calendars.FirstAllowedAsync(calendars, retryAt, NewHolidayCache(), cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Log.RetryNotPostponed(logger, exception, execution.Id);
            return retryAt;
        }
    }

    // ---------------------------------------------------------------- cursor

    /// <summary>The next due time once the definition changed, keeping the cursor: the stored due time if still valid, else (an ended job revived) the occurrence after the last one.</summary>
    public static DateTimeOffset? KeepCursor(RecurringJob row)
    {
        if (row.Schedule.MaxOccurrences is { } max && row.OccurrenceCount >= max)
        {
            return null;
        }

        if (row.NextDueAt is { } next)
        {
            return next > row.Schedule.EndAt ? null : next;
        }

        return ScheduleMath.Next(row.Name, row.Schedule, row.LastOccurrence ?? row.CreatedAt);
    }

    // ---------------------------------------------------------------- previews

    /// <summary>
    /// The next <paramref name="count"/> occurrences from <paramref name="first"/> (inclusive), calendars applied (skipped ones left out,
    /// postponed ones at their new time), stopping at the end date and at the maximum (counting from <paramref name="counted"/>).
    /// <paramref name="previous"/> is the occurrence before <paramref name="first"/>, when known (see <see cref="ScheduleMath.Next"/>).
    /// </summary>
    public async Task<IReadOnlyList<DateTimeOffset>> PreviewAsync(
        string name, JobDefinition? job, RecurringSchedule schedule, DateTimeOffset? first, int counted, int count, CancellationToken cancellationToken, DateTimeOffset? previous = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (schedule.AfterCompletion)
        {
            return first is { } only && count > 0 ? [only] : [];
        }

        CalendarSet calendars;
        try
        {
            calendars = CalendarsOf(job, schedule.TimeZone, schedule.SkipOn, schedule.PostponeOn);
        }
        catch (UnknownCalendarException exception)
        {
            throw new CronlynException(CronlynErrorCodes.ScheduleInvalid, $"The schedule of '{name}' names the calendar '{exception.Calendar}', which is not added on this node.", "Add the calendar, or change the schedule.", exception);
        }

        var cache = NewHolidayCache();
        var result = new List<DateTimeOffset>(count);
        var steps = 0;
        for (var at = first; at is { } occurrence && result.Count < count && !(counted >= schedule.MaxOccurrences) && steps++ < MaxPreviewSteps;
             (previous, at) = (occurrence, ScheduleMath.Next(name, schedule, occurrence, previous)))
        {
            var outcome = await EvaluateAsync(calendars, occurrence, cache, name, schedule, cancellationToken);
            if (outcome.SkipReason is null)
            {
                result.Add(outcome.DueAt);
                counted++;
            }
        }

        return result;
    }

    // ---------------------------------------------------------------- the due loop

    /// <summary>
    /// Creates the due occurrences of the recurring jobs of <paramref name="jobNames"/>: for each, claims the occurrence (a compare-and-set that
    /// sets a pending marker), then builds it and inserts it with the marker cleared in the same call. A job that cannot advance (unknown
    /// calendar, failing holiday provider) is pushed 1 minute on with a warning. <paramref name="cancelPrevious"/> is called with the name of a
    /// recurring job whose new occurrence cancels the previous runs, so the node signals its local ones at once. The enqueue filters, resolved
    /// from <paramref name="scope"/>, run on each occurrence before its insert. Returns whether a recurring job still has due occurrences left
    /// for the next cycle (a long downtime is read 1,000 occurrences per cycle), so the node runs that cycle at once.
    /// </summary>
    public async Task<bool> RunDueAsync(IServiceProvider scope, IJobStorage storage, DateTimeOffset now, IReadOnlyCollection<string> jobNames, Action<string> cancelPrevious, CancellationToken cancellationToken)
    {
        var moreDue = false;
        var cache = NewHolidayCache();
        foreach (var recurring in await storage.GetDueRecurringJobsAsync(now, now - StaleAfter, jobNames, MaxDuePerCycle, cancellationToken))
        {
            if (registry.Find(recurring.JobName) is not { } job)
            {
                continue;
            }

            try
            {
                moreDue |= await RunAsync(scope, storage, job, recurring, now, cache, cancelPrevious, cancellationToken);
            }
            catch (UnknownCalendarException exception)
            {
                Log.UnknownCalendar(logger, recurring.Name, exception.Calendar);
                await PushAsync(storage, recurring, now, cancellationToken);
            }
            catch (HolidayProviderException exception)
            {
                Log.HolidayProviderFailed(logger, exception.InnerException ?? exception, recurring.Name);
                await PushAsync(storage, recurring, now, cancellationToken);
            }
        }

        return moreDue;
    }

    /// <summary>Creates the due occurrences of one recurring job; returns whether due occurrences are left for the next cycle.</summary>
    private async Task<bool> RunAsync(
        IServiceProvider scope, IJobStorage storage, JobDefinition job, RecurringJob recurring, DateTimeOffset now, HolidayCache cache, Action<string> cancelPrevious, CancellationToken cancellationToken)
    {
        if (recurring.PendingOccurrence is { } pending && recurring.PendingSince <= now - StaleAfter)
        {
            // Claimed by a node that did not store it (it crashed, or is very slow): one node takes it over, the occurrence key keeps the insert single.
            var takeover = Advance(recurring, recurring.LastOccurrence, recurring.NextDueAt, pending, now, 0);
            if (await storage.TryAdvanceRecurringJobAsync(takeover, cancellationToken))
            {
                var calendars = CalendarsOf(job, recurring.Schedule.TimeZone, recurring.Schedule.SkipOn, recurring.Schedule.PostponeOn);
                var outcome = await EvaluateAsync(calendars, pending, cache, recurring.Name, recurring.Schedule, cancellationToken);
                await InsertAsync(scope, storage, job, recurring, pending, job.Options.Overlap, outcome, cancelPrevious, cancellationToken);
            }

            return false;
        }

        if (recurring.PendingOccurrence is not null || recurring.IsPaused || recurring.NextDueAt is not { } first || first > now)
        {
            return false; // another node is storing its claim, or the job was returned for a marker that has since been cleared
        }

        var set = CalendarsOf(job, recurring.Schedule.TimeZone, recurring.Schedule.SkipOn, recurring.Schedule.PostponeOn);
        if (recurring.Schedule.AfterCompletion)
        {
            await RunAfterCompletionAsync(scope, storage, job, recurring, first, now, set, cache, cancellationToken);
            return false;
        }

        var occurrences = new List<DateTimeOffset>();
        for (DateTimeOffset? at = first, previous = recurring.LastOccurrence;
             at is { } o && o <= now && occurrences.Count < MaxOccurrencesPerCycle;
             (previous, at) = (o, ScheduleMath.Next(recurring.Name, recurring.Schedule, o, previous)))
        {
            occurrences.Add(o);
        }

        var lateBefore = now - options.MisfireThreshold;
        var late = occurrences.Where(o => o < lateBefore).ToList();
        var onTime = occurrences.Where(o => o >= lateBefore).ToList();
        List<DateTimeOffset> toRun;
        switch (job.Options.Misfire)
        {
            case MisfirePolicy.Skip:
                toRun = onTime;
                break;
            case MisfirePolicy.RunOnce:
                // A full read whose next occurrence is still late is followed by more missed ones: the one catch-up is the last of them,
                // decided once the read reaches the threshold. Until then the cursor moves past each read without an execution.
                toRun = occurrences.Count == MaxOccurrencesPerCycle
                        && ScheduleMath.Next(recurring.Name, recurring.Schedule, occurrences[^1], occurrences.Count > 1 ? occurrences[^2] : recurring.LastOccurrence) is { } after
                        && after < lateBefore
                    ? []
                    : [.. late.TakeLast(1), .. onTime];
                break;
            default:
                if (late.Count == 0)
                {
                    toRun = onTime;
                    break;
                }

                // Catch-up runs one after another: the next missed occurrence is created once nothing of this recurring job is waiting or running.
                var waiting = await storage.CountJobsAsync(
                    new JobQuery { RecurringJobName = recurring.Name, States = [JobState.Scheduled, JobState.Enqueued, JobState.Running] }, cancellationToken);
                if (waiting > 0)
                {
                    return false;
                }

                toRun = [late[0]];
                break;
        }

        if (job.Options.Misfire != MisfirePolicy.RunAll && late.Count > 0)
        {
            CronlynTelemetry.Misfired.Add(
                late.Count - toRun.Count(o => o < lateBefore),
                new KeyValuePair<string, object?>(CronlynTelemetry.JobNameTag, job.Name));
        }

        if (toRun.Count == 0)
        {
            // Every due occurrence was dropped by the misfire policy: move past them without an execution.
            var dropped = occurrences[^1];
            var after = ScheduleMath.Next(recurring.Name, recurring.Schedule, dropped, occurrences.Count > 1 ? occurrences[^2] : recurring.LastOccurrence);
            return await storage.TryAdvanceRecurringJobAsync(Advance(recurring, dropped, after, null, null, 0), cancellationToken) && after <= now;
        }

        var current = recurring;
        foreach (var occurrence in toRun)
        {
            var outcome = await EvaluateAsync(set, occurrence, cache, recurring.Name, recurring.Schedule, cancellationToken);
            var added = outcome.SkipReason is null ? 1 : 0; // calendar skips do not count toward MaxOccurrences; overlap skips do
            var count = current.OccurrenceCount + added;
            var next = count >= recurring.Schedule.MaxOccurrences ? null : ScheduleMath.Next(recurring.Name, recurring.Schedule, occurrence, current.LastOccurrence);
            if (!await storage.TryAdvanceRecurringJobAsync(Advance(current, occurrence, next, occurrence, now, added), cancellationToken))
            {
                return false; // another node claimed it, or an edit overtook this read: the next poll recomputes
            }

            current = current with { LastOccurrence = occurrence, NextDueAt = next, OccurrenceCount = count };
            var overlap = occurrence >= lateBefore || job.Options.Overlap != OverlapPolicy.Skip ? job.Options.Overlap : (OverlapPolicy?)null;
            await InsertAsync(scope, storage, job, current, occurrence, overlap, outcome, cancelPrevious, cancellationToken);
            if (next is null)
            {
                return false;
            }
        }

        return false;
    }

    /// <summary>
    /// An interval measured from the end of the previous run: while the latest execution waits or runs, the check moves one interval on; once
    /// it finished at F, the next occurrence is F + interval. Overlap and misfire policies do not apply; after downtime it runs once.
    /// </summary>
    private async Task RunAfterCompletionAsync(
        IServiceProvider scope, IJobStorage storage, JobDefinition job, RecurringJob recurring, DateTimeOffset due, DateTimeOffset now, CalendarSet calendars, HolidayCache cache, CancellationToken cancellationToken)
    {
        var interval = recurring.Schedule.Interval!.Value;
        var recent = (await storage.QueryJobsAsync(new JobQuery { RecurringJobName = recurring.Name, Limit = 1 }, cancellationToken)).Items;
        var latest = recent.Count > 0 ? recent[0] : null;
        if (latest is not null && !FinalStates.Contains(latest.State))
        {
            await storage.TryAdvanceRecurringJobAsync(Advance(recurring, recurring.LastOccurrence, now + interval, null, null, 0), cancellationToken);
            return;
        }

        var occurrence = latest?.FinishedAt is { } finished ? finished + interval : due;
        if (occurrence > recurring.Schedule.EndAt)
        {
            // The previous run ended too late for another one before the end date: the recurring job has ended.
            await storage.TryAdvanceRecurringJobAsync(Advance(recurring, recurring.LastOccurrence, null, null, null, 0), cancellationToken);
            return;
        }

        if (occurrence > now)
        {
            await storage.TryAdvanceRecurringJobAsync(Advance(recurring, recurring.LastOccurrence, occurrence, null, null, 0), cancellationToken);
            return;
        }

        var outcome = await EvaluateAsync(calendars, occurrence, cache, null, null, cancellationToken);
        var added = outcome.SkipReason is null ? 1 : 0;
        var count = recurring.OccurrenceCount + added;
        DateTimeOffset? next = count >= recurring.Schedule.MaxOccurrences || now + interval > recurring.Schedule.EndAt ? null : now + interval;
        if (await storage.TryAdvanceRecurringJobAsync(Advance(recurring, occurrence, next, occurrence, now, added), cancellationToken))
        {
            await InsertAsync(scope, storage, job, recurring, occurrence, null, outcome, static _ => { }, cancellationToken);
        }
    }

    private async Task InsertAsync(
        IServiceProvider scope, IJobStorage storage, JobDefinition job, RecurringJob recurring, DateTimeOffset occurrence, OverlapPolicy? overlap,
        CalendarOutcome outcome, Action<string> cancelPrevious, CancellationToken cancellationToken)
    {
        var created = CreateOccurrence(job, recurring, occurrence, overlap, outcome, pending: true);

        // The node that claimed the occurrence runs the filters once; only a takeover after a crash runs them again, so filters stay side-effect free.
        var occurrenceJob = await EnqueueFilters.ApplyToOccurrenceAsync(scope, created, cancellationToken);
        var result = await storage.EnqueueAsync(occurrenceJob, cancellationToken);
        var state = occurrenceJob.State;
        if (result.Created && state != JobState.Skipped && occurrenceJob.Overlap is OverlapPolicy.Skip or OverlapPolicy.BufferOne)
        {
            // The storage inserts the occurrence Skipped when a run of its recurring job is in the way: read back what it stored, for the throughput.
            // ponytail: one read per created occurrence with an overlap policy; EnqueueResult could carry the stored state (a provider change).
            state = (await storage.GetJobAsync(result.Id, cancellationToken))?.State ?? state;
        }

        throughput.CountCreated(occurrenceJob with { State = state }, result);
        if (overlap == OverlapPolicy.CancelPrevious && occurrenceJob.State != JobState.Skipped)
        {
            cancelPrevious(recurring.Name);
        }
    }

    /// <summary>A recurring job that cannot advance is due again in 1 minute, its last occurrence unchanged, so it never starves the others.</summary>
    private static Task<bool> PushAsync(IJobStorage storage, RecurringJob recurring, DateTimeOffset now, CancellationToken cancellationToken)
        => storage.TryAdvanceRecurringJobAsync(
            Advance(recurring, recurring.LastOccurrence, now + StaleAfter, recurring.PendingOccurrence, recurring.PendingSince, 0), cancellationToken);

    private static RecurringJobAdvance Advance(
        RecurringJob current, DateTimeOffset? lastOccurrence, DateTimeOffset? nextDueAt, DateTimeOffset? pendingOccurrence, DateTimeOffset? pendingSince, int added)
        => new()
        {
            Name = current.Name,
            ExpectedRevision = current.Revision,
            ExpectedLastOccurrence = current.LastOccurrence,
            ExpectedPendingSince = current.PendingSince,
            LastOccurrence = lastOccurrence,
            NextDueAt = nextDueAt,
            PendingOccurrence = pendingOccurrence,
            PendingSince = pendingSince,
            OccurrencesAdded = added,
        };

    // ---------------------------------------------------------------- startup

    /// <summary>
    /// Validates the calendars and every declaration in code and configuration, and remembers the declarations. Throws on the first error:
    /// an invalid name, schedule or payload, an unknown calendar, two declarations with the same name, an invalid configuration entry.
    /// </summary>
    public IReadOnlyList<Declaration> LoadDeclarations()
    {
        if (_declarations is not null)
        {
            return _declarations;
        }

        Calendars.Validate(options.Calendars.Values);
        var declarations = new List<Declaration>();
        foreach (var job in registry.All)
        {
            foreach (var calendar in job.Options.SkipCalendars.Concat(job.Options.PostponeCalendars).Where(c => !options.Calendars.ContainsKey(c)))
            {
                throw new CronlynException(
                    CronlynErrorCodes.ScheduleInvalid,
                    $"Job '{job.Name}' names the calendar '{calendar}', which is not added.",
                    $"Call cronlyn.AddCalendar(\"{calendar}\", ...), or fix the name.");
            }

            foreach (var declared in job.Options.Schedules)
            {
                var name = declared.Name ?? job.Name;
                ScheduleMath.ValidateName(name);
                ScheduleMath.Validate(name, declared.Schedule, options.Calendars.ContainsKey);
                var payload = declared.Payload is null ? null : job.SerializePayload(declared.Payload);
                declarations.Add(new Declaration(name, job.Name, declared.Schedule, payload, RecurringJobSource.Code));
            }
        }

        foreach (var section in options.RecurringJobSections)
        {
            foreach (var entry in section.GetChildren())
            {
                if (ParseEntry(entry) is { } declaration)
                {
                    declarations.Add(declaration);
                }
            }
        }

        if (declarations.GroupBy(d => d.Name, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1) is { Key: var duplicate })
        {
            throw new CronlynException(
                CronlynErrorCodes.ScheduleInvalid,
                $"Two declarations name the recurring job '{duplicate}'.",
                "Give each RunOn(schedule, recurringJobName) and each configuration entry its own name; RunOn without a name uses the job's name.");
        }

        return _declarations = declarations;
    }

    /// <summary>True when every configuration section the node reads exists, so a deleted entry can be removed: a source that failed to load removes nothing.</summary>
    private bool ConfigurationRemoves => options.RecurringJobSections.Count > 0
        && options.RecurringJobSections.All(s => s is IConfigurationSection section ? section.Exists() : s.GetChildren().Any());

    /// <summary>
    /// Seeds the declarations (insert, or overwrite when the fingerprint changed, else keep the runtime state), removes the declared rows no
    /// longer declared (code rows of job types registered here, configuration rows when every section exists; runtime rows never), and
    /// computes a due time for rows that have none (rows migrated from 0.1).
    /// </summary>
    public async Task SeedAsync(IJobStorage storage, CancellationToken cancellationToken)
    {
        var declarations = LoadDeclarations();
        var now = timeProvider.GetUtcNow();
        foreach (var declaration in declarations)
        {
            await SeedAsync(storage, declaration, now, cancellationToken);
        }

        var declared = declarations.Select(d => d.Name).ToHashSet(StringComparer.Ordinal);
        var configurationRemoves = ConfigurationRemoves;
        string? cursor = null;
        do
        {
            var page = await storage.QueryRecurringJobsAsync(null, cursor, 500, cancellationToken);
            foreach (var row in page.Items)
            {
                var removable = !options.IsClient && !declared.Contains(row.Name) && row.Source switch
                {
                    RecurringJobSource.Code => registry.Find(row.JobName) is not null,
                    RecurringJobSource.Configuration => configurationRemoves,
                    _ => false,
                };
                if (removable)
                {
                    if (await storage.RemoveRecurringJobAsync(row.Name, row.Revision, cancellationToken))
                    {
                        Log.RecurringJobRemoved(logger, row.Name, row.Source);
                        await storage.AppendAuditAsync(new AuditEntry
                        {
                            Timestamp = now,
                            Actor = $"startup:{options.Node.Name}",
                            Source = "code",
                            Action = "remove-recurring",
                            Target = row.Name,
                            Result = $"no longer declared in {row.Source.ToString().ToLowerInvariant()}",
                        }, cancellationToken);
                    }
                }
                else if (row is { IsPaused: false, NextDueAt: null } && !(row.OccurrenceCount >= row.Schedule.MaxOccurrences)
                         && ScheduleMath.Next(row.Name, row.Schedule, row.LastOccurrence ?? row.CreatedAt) is { } next)
                {
                    await storage.SaveRecurringJobAsync(
                        new RecurringJobWrite { Job = row with { NextDueAt = next }, ExpectedRevision = row.Revision, ExpectedLastOccurrence = row.LastOccurrence },
                        cancellationToken);
                }
            }

            cursor = page.NextCursor;
        }
        while (cursor is not null);
    }

    private static async Task SeedAsync(IJobStorage storage, Declaration declaration, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var fingerprint = ScheduleMath.Fingerprint(declaration.Schedule, declaration.Payload);
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var existing = await storage.GetRecurringJobAsync(declaration.Name, cancellationToken);
            RecurringJob row;
            if (existing is null)
            {
                row = new RecurringJob
                {
                    Name = declaration.Name,
                    JobName = declaration.JobName,
                    Schedule = declaration.Schedule,
                    Payload = declaration.Payload,
                    Source = declaration.Source,
                    SeedFingerprint = fingerprint,
                    CreatedAt = now,
                    UpdatedAt = now,
                    UpdatedBy = "code",
                    NextDueAt = ScheduleMath.Next(declaration.Name, declaration.Schedule, now),
                };
            }
            else if (existing.SeedFingerprint == fingerprint)
            {
                return; // unchanged declaration: the runtime state (a runtime change, the pause) is kept
            }
            else if (existing.SeedFingerprint == ScheduleMath.LegacyFingerprint(declaration.Schedule.Cron, declaration.Schedule.TimeZone))
            {
                // Migrated from 0.1 with the same declared cron: an operator's 0.1 runtime change survives.
                row = existing with { SeedFingerprint = fingerprint, Payload = declaration.Payload, Source = declaration.Source };
            }
            else
            {
                var restart = existing.JobName != declaration.JobName || !ScheduleMath.SameTiming(existing.Schedule, declaration.Schedule);
                row = existing with
                {
                    JobName = declaration.JobName,
                    Schedule = declaration.Schedule,
                    Payload = declaration.Payload,
                    Source = declaration.Source,
                    SeedFingerprint = fingerprint,
                    UpdatedAt = now,
                    UpdatedBy = "code",
                    OccurrenceCount = restart ? 0 : existing.OccurrenceCount,
                };
                row = row with { NextDueAt = restart ? ScheduleMath.Next(row.Name, row.Schedule, now) : KeepCursor(row) };
            }

            if (await storage.SaveRecurringJobAsync(
                new RecurringJobWrite { Job = row, ExpectedRevision = existing?.Revision ?? 0, ExpectedLastOccurrence = existing?.LastOccurrence }, cancellationToken))
            {
                return;
            }
        }

        throw new InvalidOperationException($"Could not seed the recurring job '{declaration.Name}': it kept changing during the seed.");
    }

    /// <summary>One configuration entry, or null when it is disabled. Throws naming the key path of the first invalid value.</summary>
    private Declaration? ParseEntry(IConfigurationSection entry)
    {
        if (Parse<bool>(entry, "Enabled", bool.TryParse) is false)
        {
            return null;
        }

        var jobName = entry["Job"] is { Length: > 0 } job ? job : throw InvalidEntry(entry, "Job", "is missing: name the job type each occurrence runs");
        var schedule = new RecurringSchedule
        {
            Cron = Text(entry, "Cron"),
            Interval = Parse<TimeSpan>(entry, "Interval", (string? s, out TimeSpan v) => TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out v)),
            AfterCompletion = Parse<bool>(entry, "AfterCompletion", bool.TryParse) ?? false,
            TimeZone = Text(entry, "TimeZone"),
            StartAt = Parse<DateTimeOffset>(entry, "StartAt", ParseInstant),
            EndAt = Parse<DateTimeOffset>(entry, "EndAt", ParseInstant),
            MaxOccurrences = Parse<int>(entry, "MaxOccurrences", (string? s, out int v) => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v)),
            SkipOn = Text(entry, "SkipOn"),
            PostponeOn = Text(entry, "PostponeOn"),
        };

        var payload = Text(entry, "Payload");
        if (payload is not null)
        {
            try
            {
                using var document = JsonDocument.Parse(payload);
                if (registry.Find(jobName)?.PayloadTypeInfo is { } typeInfo)
                {
                    JsonSerializer.Deserialize(payload, typeInfo);
                }
            }
            catch (JsonException exception)
            {
                throw InvalidEntry(entry, "Payload", $"is not a valid payload for '{jobName}': {exception.Message}", exception);
            }
        }

        try
        {
            ScheduleMath.ValidateName(entry.Key);
            ScheduleMath.Validate(entry.Key, schedule, options.Calendars.ContainsKey);
        }
        catch (CronlynException exception)
        {
            throw new CronlynException(exception.Code, $"The configuration entry {entry.Path} is invalid: {exception.Message}", exception.Fix, exception);
        }

        return new Declaration(entry.Key, jobName, schedule, payload, RecurringJobSource.Configuration);
    }

    private delegate bool TryParse<T>(string? text, out T value);

    private static T? Parse<T>(IConfigurationSection entry, string key, TryParse<T> parse)
        where T : struct
        => Text(entry, key) is not { } text ? null
            : parse(text, out var value) ? value
            : throw InvalidEntry(entry, key, $"has the value '{text}', which is not a valid {typeof(T).Name}");

    private static bool ParseInstant(string? text, out DateTimeOffset value)
        => DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out value);

    private static string? Text(IConfigurationSection entry, string key) => entry[key] is { Length: > 0 } value ? value : null;

    private static CronlynException InvalidEntry(IConfigurationSection entry, string key, string problem, Exception? inner = null)
        => new(CronlynErrorCodes.ScheduleInvalid, $"{entry.GetSection(key).Path} {problem}.", "Fix the configuration entry, or set Enabled to false.", inner);

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Warning, Message = "Recurring job {Name} names the calendar {Calendar}, which this node does not know; it is pushed 1 minute on.")]
        public static partial void UnknownCalendar(ILogger logger, string name, string calendar);

        [LoggerMessage(Level = LogLevel.Warning, Message = "A holiday provider failed for recurring job {Name}; it is pushed 1 minute on.")]
        public static partial void HolidayProviderFailed(ILogger logger, Exception exception, string name);

        [LoggerMessage(Level = LogLevel.Information, Message = "Removed recurring job {Name}, no longer declared in {Source}.")]
        public static partial void RecurringJobRemoved(ILogger logger, string name, RecurringJobSource source);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Could not move the retry of job {JobId} out of its calendars; it keeps its retry time.")]
        public static partial void RetryNotPostponed(ILogger logger, Exception exception, JobId jobId);
    }
}
