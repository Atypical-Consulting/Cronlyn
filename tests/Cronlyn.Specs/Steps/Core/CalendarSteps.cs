using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Cronlyn.Specs.Steps.Core;

/// <summary>A holiday provider that answers from a list (or throws) and counts the years it was asked for.</summary>
public sealed class TestHolidayProvider(IReadOnlyCollection<DateOnly>? holidays) : IHolidayProvider
{
    public ConcurrentQueue<int> Years { get; } = new();

    public ValueTask<IReadOnlyCollection<DateOnly>> GetHolidaysAsync(int year, CancellationToken cancellationToken)
    {
        Years.Enqueue(year);
        return holidays is null
            ? throw new HttpRequestException("Simulated holiday service outage.")
            : ValueTask.FromResult<IReadOnlyCollection<DateOnly>>([.. holidays.Where(d => d.Year == year)]);
    }
}

/// <summary>CORE: Calendars.feature (and the calendar scenarios of JobDiagnosis.feature).</summary>
[Binding]
public sealed partial class CalendarSteps(CronlynTestContext context, RecurringState state, CoreState core)
{
    private static readonly string[] Months = CultureInfo.InvariantCulture.DateTimeFormat.MonthNames;

    /// <summary>
    /// A list of rules: day names, "every day between HH:mm and HH:mm", "December 25 every year", dates, optionally ", except DATE".
    /// For example: <c>Saturday and Sunday, every day between 18:00 and 08:00, 2026-12-25 and 2027-01-01</c>.
    /// </summary>
    [Given(@"^the calendar ""([^""]+)""((?: in time zone ""[^""]+"")?) blocks (.+?)((?:, except \d{4}-\d\d-\d\d)?)$")]
    public void GivenTheCalendarBlocks(string name, string timeZonePart, string rules, string exceptPart)
    {
        var timeZone = RecurringJobSteps.Quoted(timeZonePart);
        var matches = Rule().Matches(rules);
        Rule().Replace(rules, string.Empty).Replace("and", string.Empty, StringComparison.Ordinal).Trim(' ', ',').ShouldBeEmpty($"Unrecognized calendar rules: {rules}");
        // The nodes and the host of the MCP endpoint and the HTTP API (its previews apply calendars too).
        void Add(CronlynBuilder cronlyn) => cronlyn.AddCalendar(name, calendar =>
        {
            if (timeZone is not null)
            {
                calendar.InTimeZone(timeZone);
            }

            foreach (Match match in matches)
            {
                if (match.Groups["from"].Success)
                {
                    calendar.Between(Time(match.Groups["from"].Value), Time(match.Groups["to"].Value));
                }
                else if (match.Groups["month"].Success)
                {
                    calendar.EveryYearOn(Array.IndexOf(Months, match.Groups["month"].Value) + 1, int.Parse(match.Groups["day"].Value, CultureInfo.InvariantCulture));
                }
                else if (match.Groups["date"].Success)
                {
                    calendar.On(DateOnly.Parse(match.Groups["date"].Value, CultureInfo.InvariantCulture));
                }
                else
                {
                    calendar.On(Enum.Parse<DayOfWeek>(match.Groups["weekday"].Value));
                }
            }

            if (exceptPart.Length > 0)
            {
                calendar.Except(DateOnly.Parse(exceptPart.Split(' ')[^1], CultureInfo.InvariantCulture));
            }
        });
        context.CronlynConfiguration.Add(Add);
        context.McpCronlynConfiguration.Add(Add);
    }

    [Given(@"^a holiday provider returns (\S+) for the year (\d+)$")]
    public void GivenAHolidayProviderReturns(string date, int year)
    {
        var holiday = DateOnly.Parse(date, CultureInfo.InvariantCulture);
        holiday.Year.ShouldBe(year);
        state.Holidays = new TestHolidayProvider([holiday]);
    }

    [Given(@"^a holiday provider that throws$")]
    public void GivenAHolidayProviderThatThrows() => state.Holidays = new TestHolidayProvider(null);

    [Given(@"^the calendar ""([^""]+)"" takes its holidays from that provider$")]
    public void GivenTheCalendarTakesItsHolidaysFromThatProvider(string name)
    {
        var provider = state.Holidays.ShouldNotBeNull();
        context.CronlynConfiguration.Add(cronlyn => cronlyn.AddCalendar(name, calendar => calendar.Holidays(_ => provider)));
    }

    [Then(@"^the holiday provider was asked for the year (\d+)$")]
    public void ThenTheHolidayProviderWasAsked(int year) => state.Holidays.ShouldNotBeNull().Years.ShouldContain(year);

    [Then(@"^the holiday provider was asked (\d+) times? for the year (\d+)$")]
    public void ThenTheHolidayProviderWasAskedTimes(int times, int year) => state.Holidays.ShouldNotBeNull().Years.Count(y => y == year).ShouldBe(times);

    [Given(@"^""([^""]+)"" runs with cron ""([^""]+)"", (skipping|postponed) on ""([^""]+)""$")]
    public void GivenRunsWithCronOnCalendar(string name, string cron, string mode, string calendar)
        => context.RegisterJob(name, job => job.RunOn(
            mode == "skipping" ? new RecurringSchedule { Cron = cron, SkipOn = calendar } : new RecurringSchedule { Cron = cron, PostponeOn = calendar }));

    [Given(@"^""([^""]+)"" is postponed on ""([^""]+)""((?: and skips on ""[^""]+"")?)$")]
    public void GivenIsPostponedOn(string name, string calendar, string skipPart)
        => context.RegisterJob(name, job =>
        {
            job.PostponeOn(calendar);
            if (RecurringJobSteps.Quoted(skipPart) is { } skip)
            {
                job.SkipOn(skip);
            }
        });

    [Given(@"^""([^""]+)"" skips on ""([^""]+)""$")]
    public void GivenSkipsOn(string name, string calendar) => context.RegisterJob(name, job => job.SkipOn(calendar));

    [Given(@"^""([^""]+)"" fails on its first attempt$")]
    public void GivenFailsOnItsFirstAttempt(string name)
        => context.Runs.SetBehaviour(name, run => run.Attempt == 1 ? Task.FromException(new InvalidOperationException("Simulated first failure.")) : Task.CompletedTask);

    [When(@"^I enqueue ""([^""]+)""((?: postponed on ""[^""]+"")?)$")]
    public async Task WhenIEnqueue(string name, string postponePart)
    {
        var options = RecurringJobSteps.Quoted(postponePart) is { } calendar ? new EnqueueOptions { PostponeOn = calendar } : null;
        try
        {
            context.LastResult = await context.EnqueueAsync(name, options: options);
        }
        catch (CronlynException exception)
        {
            context.LastResult = exception;
        }

        await context.WaitUntilIdleAsync();
    }

    [When(@"^I schedule ""([^""]+)"" to run at (\S+), skipping on ""([^""]+)""$")]
    public async Task WhenIScheduleSkippingOn(string name, string at, string calendar)
    {
        await context.EnsureStartedAsync();
        context.LastJobId = await context.Scheduler.ScheduleAsync(name, null, CronlynTestContext.ParseTime(at), new EnqueueOptions { SkipOn = calendar });
        await context.WaitUntilIdleAsync();
    }

    [Then(@"^the job is due at ([^\s,]+)((?:, postponed from \S+ with the reason ""[^""]+"")?)((?: for its second attempt)?)$")]
    public async Task ThenTheJobIsDueAt(string at, string postponedPart, string secondAttemptPart)
    {
        var job = await LastJobAsync();
        job.DueAt.ShouldBe(CronlynTestContext.ParseTime(at));
        if (postponedPart.Length > 0)
        {
            var from = CronlynTestContext.ParseTime(postponedPart.Split(' ')[3]);
            DateTimeOffset.Parse(job.Metadata["cronlyn.postponed_from"], CultureInfo.InvariantCulture).ShouldBe(from);
            job.Metadata["cronlyn.postpone_reason"].ShouldBe(RecurringJobSteps.Quoted(postponedPart));
        }

        if (secondAttemptPart.Length > 0)
        {
            (job.State, job.Attempt).ShouldBe((JobState.Scheduled, 1));
        }
    }

    [Then(@"^the job's skip reason is ""([^""]+)""$")]
    public async Task ThenTheSkipReasonIs(string reason) => (await LastJobAsync()).Metadata["cronlyn.skip_reason"].ShouldBe(reason);

    [Then(@"^that execution was postponed from (\S+)$")]
    public async Task ThenThatExecutionWasPostponedFrom(string from)
    {
        var run = context.Runs.Of(context.RegisteredJobNames.Single()).ShouldHaveSingleItem();
        var job = (await context.Scheduler.GetJobAsync(run.JobId)).ShouldNotBeNull();
        DateTimeOffset.Parse(job.Metadata["cronlyn.postponed_from"], CultureInfo.InvariantCulture).ShouldBe(CronlynTestContext.ParseTime(from));
    }

    [Then(@"^(\d+) occurrences of ""([^""]+)"" are recorded as Skipped, from (\d\d:\d\d) to (\d\d:\d\d)$")]
    public async Task ThenOccurrencesAreSkipped(int count, string name, string from, string to)
    {
        var skipped = (await context.Scheduler.GetExecutionsAsync(name)).Where(j => j.State == JobState.Skipped).OrderBy(j => j.DueAt).ToList();
        skipped.Count.ShouldBe(count);
        skipped[0].DueAt.UtcDateTime.ToString("HH:mm", CultureInfo.InvariantCulture).ShouldBe(from);
        skipped[^1].DueAt.UtcDateTime.ToString("HH:mm", CultureInfo.InvariantCulture).ShouldBe(to);
        skipped.Select(j => j.DueAt).ShouldBe(Enumerable.Range(0, count).Select(i => skipped[0].DueAt.AddHours(i)));
    }

    [Then(@"^""([^""]+)"" has run (\d+) times?, for ""([^""]+)"" at (\S+)$")]
    public async Task ThenHasRunFor(string name, int times, string recurringJobName, string at)
    {
        await context.WaitUntilIdleAsync();
        var runs = context.Runs.Of(name);
        runs.Count.ShouldBe(times);
        foreach (var run in runs)
        {
            run.StartedAt.ShouldBe(CronlynTestContext.ParseTime(at));
            (await context.Scheduler.GetJobAsync(run.JobId)).ShouldNotBeNull().RecurringJobName.ShouldBe(recurringJobName);
        }
    }

    [Then(@"^a warning names the recurring job ""([^""]+)"" and the calendar ""([^""]+)""$")]
    public void ThenAWarningNames(string name, string calendar)
        => core.Logs.Entries.ShouldContain(e => e.Message.Contains(name, StringComparison.Ordinal) && e.Message.Contains(calendar, StringComparison.Ordinal));

    [Then(@"^(\d+) executions of ""([^""]+)"" are created$")]
    public async Task ThenExecutionsAreCreated(int count, string name)
    {
        await context.WaitUntilIdleAsync();
        (await context.Scheduler.GetExecutionsAsync(name)).Count.ShouldBe(count);
    }

    private async Task<JobExecution> LastJobAsync()
    {
        await context.WaitUntilIdleAsync();
        var id = context.LastJobId ?? throw new InvalidOperationException("No job in this scenario.");
        return (await context.Scheduler.GetJobAsync(id)).ShouldNotBeNull();
    }

    private static TimeOnly Time(string text) => TimeOnly.Parse(text, CultureInfo.InvariantCulture);

    [GeneratedRegex(@"every day between (?<from>\d\d:\d\d) and (?<to>\d\d:\d\d)|(?<month>January|February|March|April|May|June|July|August|September|October|November|December) (?<day>\d+) every year|(?<date>\d{4}-\d\d-\d\d)|(?<weekday>Monday|Tuesday|Wednesday|Thursday|Friday|Saturday|Sunday)")]
    private static partial Regex Rule();
}
