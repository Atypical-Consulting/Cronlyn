namespace Cronlyn.Demo.Demos;

// Shows: IScheduleParser at startup. "every weekday at 9am Brussels time" is parsed by local rules (no LLM) and applied to
// "weekday-digest" with AddOrUpdateRecurringAsync. "every morning before the stand-up" is unknown to the rules, so it falls back to the
// default model (the scripted one unless you configure a real LLM). "twice a month" is ambiguous: CRN-SCHED-AMBIGUOUS with alternatives.
// Visible: the home page (each phrase, its cron, time zone and next occurrences) and /cronlyn/jobs/weekday-digest.

[CronlynJob("weekday-digest")]
public sealed class WeekdayDigest(ILogger<WeekdayDigest> logger) : IJob
{
    public Task ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        logger.LogInformation("Sending the weekday digest");
        return Task.CompletedTask;
    }
}

public sealed class NaturalLanguageDemo : IDemo
{
    private static readonly string[] Phrases = ["every weekday at 9am Brussels time", "every morning before the stand-up", "twice a month"];

    public DemoInfo Info { get; } = new(
        "Natural-language schedules",
        "IScheduleParser turns plain English into a cron expression and a time zone at startup; the first result schedules weekday-digest.",
        "The grey box (parsed at startup), and the schedule of weekday-digest.",
        "weekday-digest");

    public IReadOnlyList<string> Facts { get; private set; } = [];

    public void Register(CronlynBuilder cronlyn) => cronlyn.AddWeekdayDigestJob();

    public async Task RunAsync(DemoRound round, CancellationToken cancellationToken)
    {
        if (round.Number > 0)
        {
            return;
        }

        var parser = round.Services.GetRequiredService<IScheduleParser>();
        var facts = new List<string>();
        foreach (var phrase in Phrases)
        {
            try
            {
                var result = await parser.ParseAsync(phrase, cancellationToken);
                var next = string.Join(", ", result.NextOccurrences.Take(3).Select(o => o.ToString("ddd yyyy-MM-dd HH:mm zzz", System.Globalization.CultureInfo.InvariantCulture)));
                facts.Add($"\"{phrase}\" → {result.Cron ?? $"every {result.Schedule.Interval}"} ({result.TimeZone}): \"{parser.Describe(result.Schedule)}\"; next {next}");
                if (phrase == Phrases[0])
                {
                    await round.Jobs.AddOrUpdateRecurringAsync("weekday-digest", "weekday-digest", result.Schedule, cancellationToken: cancellationToken);
                }
            }
            catch (CronlynException error)
            {
                facts.Add($"\"{phrase}\" → {error.Code}: {error.Message}");
            }
        }

        Facts = facts;
    }
}
