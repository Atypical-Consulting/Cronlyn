using Cronlyn.Engine;
using Microsoft.Extensions.Time.Testing;

namespace Cronlyn.Tests;

/// <summary>The rule-based natural-language parser of docs/scheduling.md, against the cron describer and the cron engine.</summary>
public class ScheduleParserTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);

    private static readonly RuleBasedScheduleParser Parser = new(new FakeTimeProvider(Now));

    [Theory]
    [InlineData("every 30 seconds", "*/30 * * * * *", "UTC")]
    [InlineData("every second", "* * * * * *", "UTC")]
    [InlineData("every 15 minutes", "*/15 * * * *", "UTC")]
    [InlineData("every minute", "* * * * *", "UTC")]
    [InlineData("every 6 hours", "0 */6 * * *", "UTC")]
    [InlineData("hourly", "0 * * * *", "UTC")]
    [InlineData("every hour", "0 * * * *", "UTC")]
    [InlineData("daily at 9:30 PM", "30 21 * * *", "UTC")]
    [InlineData("every day at 12am", "0 0 * * *", "UTC")]
    [InlineData("each day at 12pm", "0 12 * * *", "UTC")]
    [InlineData("every day at noon Brussels time", "0 12 * * *", "Europe/Brussels")]
    [InlineData("every day at midnight gmt", "0 0 * * *", "UTC")]
    [InlineData("every day", "0 0 * * *", "UTC")]
    [InlineData("every weekday at 07:05 new york time", "5 7 * * 1-5", "America/New_York")]
    [InlineData("on weekday at 8am in Europe/Paris", "0 8 * * 1-5", "Europe/Paris")]
    [InlineData("every weekend at 10am Tokyo time", "0 10 * * 0,6", "Asia/Tokyo")]
    [InlineData("every Monday and Thursday at 6:15 america/new_york", "15 6 * * 1,4", "America/New_York")]
    [InlineData("every Sundays at 2am Los Angeles time", "0 2 * * 0", "America/Los_Angeles")]
    [InlineData("every month on the 1st at 9am UTC time", "0 9 1 * *", "UTC")]
    [InlineData("on the 22nd of every month at 23:59", "59 23 22 * *", "UTC")]
    [InlineData("every month on the 31 at 0:00", "0 0 31 * *", "UTC")]
    [InlineData("monthly", "0 0 1 * *", "UTC")]
    [InlineData("every 1 minutes", "*/1 * * * *", "UTC")]
    [InlineData("  EVERY  Day\tAT 9AM. ", "0 9 * * *", "UTC")]
    public async Task A_recognized_phrase_gives_its_cron_its_zone_and_the_next_5_occurrences(string phrase, string cron, string zone)
    {
        var result = await Parser.ParseAsync(phrase);
        (result.Cron, result.TimeZone).ShouldBe((cron, zone));
        result.NextOccurrences.ShouldBe(CronSchedule.Parse(cron, zone).NextOccurrences(Now, 5));
    }

    [Fact]
    public async Task The_next_occurrences_start_after_now()
    {
        var result = await Parser.ParseAsync("every day at 9am");
        result.NextOccurrences.ShouldBe([.. Enumerable.Range(5, 5).Select(d => new DateTimeOffset(2026, 12, d, 9, 0, 0, TimeSpan.Zero))]);
    }

    [Fact]
    public void An_ambiguous_phrase_proposes_precise_alternatives_anywhere_in_the_text()
    {
        var error = Should.Throw<CronlynException>(() => Parser.ParseAsync("please, run it TWICE A MONTH at 9am").GetAwaiter().GetResult());
        error.Code.ShouldBe(CronlynErrorCodes.ScheduleAmbiguous);
        error.Message.ShouldContain("please, run it TWICE A MONTH at 9am");
        error.Alternatives.Count.ShouldBeGreaterThanOrEqualTo(2);
        foreach (var alternative in error.Alternatives)
        {
            var cron = alternative[(alternative.AsSpan().LastIndexOf('(') + 1)..^1];
            CronSchedule.Parse(cron, null).Next(Now).ShouldNotBeNull();
            error.Message.ShouldContain(alternative);
        }

        var first = error.Alternatives[0];
        error.Fix.ShouldContain($"\"{first[..first.IndexOf(" (", StringComparison.Ordinal)]}\"");
        error.HelpLink.ShouldBe($"https://cronlyn.dev/errors/{CronlynErrorCodes.ScheduleAmbiguous}");
    }

    [Theory]
    [InlineData("twice a week")]
    [InlineData("twice a day")]
    [InlineData("biweekly")]
    [InlineData("bimonthly")]
    [InlineData("fortnightly")]
    [InlineData("every other day")]
    [InlineData("every other week")]
    [InlineData("a few times a day")]
    [InlineData("several times a day")]
    public void Every_ambiguous_phrase_is_refused(string phrase) =>
        Should.Throw<CronlynException>(() => Parser.ParseAsync(phrase).GetAwaiter().GetResult()).Code.ShouldBe(CronlynErrorCodes.ScheduleAmbiguous);

    /// <summary>"every 45 minutes" used to give */45 (runs at :00 and :45) and "every 90 minutes" or "every 24 hours" an exception without a code: an interval must be a proper divisor of its cycle.</summary>
    [Theory]
    [InlineData("every day at 25:00")]
    [InlineData("every day at 13pm")]
    [InlineData("every day at 0am")]
    [InlineData("every day at 9:60")]
    [InlineData("every month on the 32nd")]
    [InlineData("every month on the 0th")]
    [InlineData("every 0 minutes")]
    [InlineData("every 1.5 hours")]
    [InlineData("every -5 minutes")]
    [InlineData("every day at")]
    [InlineData("whenever possible")]
    public void A_phrase_the_rules_do_not_know_is_unrecognized(string phrase)
    {
        var error = Should.Throw<CronlynException>(() => Parser.ParseAsync(phrase).GetAwaiter().GetResult());
        error.Code.ShouldBe(CronlynErrorCodes.ScheduleUnrecognized);
        error.Message.ShouldContain(phrase);
        error.Alternatives.ShouldBeEmpty();
        error.Fix.ShouldContain("cron expression");
    }

    /// <summary>An interval cron cannot express (a step that does not divide the minute, hour or day) is kept as an interval, without a cron.</summary>
    [Theory]
    [InlineData("every 45 minutes", "00:45:00")]
    [InlineData("every 90 minutes", "01:30:00")]
    [InlineData("every 7 seconds", "00:00:07")]
    [InlineData("every 5 hours", "05:00:00")]
    [InlineData("every 60 seconds", "00:01:00")]
    [InlineData("every 24 hours", "1.00:00:00")]
    public async Task An_interval_cron_cannot_express_is_an_interval(string phrase, string interval)
    {
        var result = await Parser.ParseAsync(phrase);
        result.Cron.ShouldBeNull();
        result.Schedule.ShouldBe(new RecurringSchedule { Interval = TimeSpan.Parse(interval, System.Globalization.CultureInfo.InvariantCulture) });
        result.NextOccurrences[0].ShouldBe(Now + result.Schedule.Interval!.Value);
        Parser.Describe(result.Schedule).ShouldStartWith("Every ");
    }

    [Theory]
    [InlineData("every 3 days at 09:00", "3.00:00:00", "2026-12-05T09:00:00+00:00", null)]
    [InlineData("every 2 weeks on Monday at 09:00", "14.00:00:00", "2026-12-07T09:00:00+00:00", null)]
    [InlineData("every 2 weeks on Monday at 09:00 Brussels time", "14.00:00:00", "2026-12-07T09:00:00+01:00", "Europe/Brussels")]
    public async Task Intervals_of_days_and_weeks_start_at_their_first_time(string phrase, string interval, string start, string? timeZone)
    {
        var result = await Parser.ParseAsync(phrase);
        result.Schedule.ShouldBe(new RecurringSchedule
        {
            Interval = TimeSpan.Parse(interval, System.Globalization.CultureInfo.InvariantCulture),
            StartAt = DateTimeOffset.Parse(start, System.Globalization.CultureInfo.InvariantCulture),
            TimeZone = timeZone,
        });
        result.NextOccurrences[0].ShouldBe(DateTimeOffset.Parse(start, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("on the second Monday of every month at 8am", "0 8 * * 1#2", "On the second Monday of every month at 08:00")]
    [InlineData("on the first Monday of every month at 8am", "0 8 * * 1#1", "On the first Monday of every month at 08:00")]
    [InlineData("on the last day of every month at 18:00", "0 18 L * *", "On the last day of every month at 18:00")]
    [InlineData("on the last Friday of every month at 17:00", "0 17 * * 5L", "On the last Friday of every month at 17:00")]
    public async Task Phrases_cron_needs_extras_for(string phrase, string cron, string description)
    {
        (await Parser.ParseAsync(phrase)).Cron.ShouldBe(cron);
        Parser.Describe(cron).ShouldBe(description);
    }

    [Fact]
    public void A_fixed_interval_is_described_in_plain_english()
        => Parser.Describe(new RecurringSchedule { Interval = TimeSpan.FromMinutes(45) }).ShouldBe("Every 45 minutes");

    [Fact]
    public void Blank_text_is_an_argument_error()
    {
        Should.Throw<ArgumentException>(() => Parser.ParseAsync("  ").GetAwaiter().GetResult());
        Should.Throw<ArgumentException>(() => Parser.ParseAsync(null!).GetAwaiter().GetResult());
    }

    [Theory]
    [InlineData("0 2 * * 0", "Every Sunday at 02:00")]
    [InlineData("0 9 * * 1-5", "Every weekday at 09:00")]
    [InlineData("30 8 * * *", "Every day at 08:30")]
    [InlineData("0 9,21 * * *", "Every day at 09:00 and 21:00")]
    [InlineData("0 9 * * 6,0", "Every Saturday and Sunday at 09:00")]
    [InlineData("0 9 * * 7", "Every Sunday at 09:00")]
    [InlineData("0 9 1,15 * *", "Every month on day 1 and 15 at 09:00")]
    [InlineData("0 9 24 12 *", "Every year on December 24 at 09:00")]
    [InlineData("0 9 1 1 *", "Every year on January 1 at 09:00")]
    [InlineData("15 * * * *", "Every hour at minute 15")]
    [InlineData("15 */2 * * *", "Every 2 hours at minute 15")]
    [InlineData("0 */6 * * *", "Every 6 hours")]
    [InlineData("0 0 9 * * *", "Every day at 09:00")]
    [InlineData("*/10 * * * * *", "Every 10 seconds")]
    [InlineData("* * * * * *", "Every second")]
    [InlineData("5 * * * * *", "At cron schedule \"5 * * * * *\"")]
    [InlineData("30 0 9 * * *", "At cron schedule \"30 0 9 * * *\"")]
    [InlineData("0 9 1 * 1", "At cron schedule \"0 9 1 * 1\"")]
    [InlineData("0 9 * 6 *", "At cron schedule \"0 9 * 6 *\"")]
    [InlineData("0 9 * 1-3 *", "At cron schedule \"0 9 * 1-3 *\"")]
    [InlineData("0 9 1 1-3 *", "At cron schedule \"0 9 1 1-3 *\"")]
    [InlineData("0 9 1-5 * *", "At cron schedule \"0 9 1-5 * *\"")]
    [InlineData("0 9-17 * * *", "At cron schedule \"0 9-17 * * *\"")]
    [InlineData("*/5 9 * * *", "At cron schedule \"*/5 9 * * *\"")]
    [InlineData("*/5 */2 * * *", "At cron schedule \"*/5 */2 * * *\"")]
    [InlineData("0 * * * 1", "At cron schedule \"0 * * * 1\"")]
    [InlineData("0 * 1 * *", "At cron schedule \"0 * 1 * *\"")]
    [InlineData("0-5 * * * *", "At cron schedule \"0-5 * * * *\"")]
    [InlineData("0 9 * * 1-3", "At cron schedule \"0 9 * * 1-3\"")]
    [InlineData("0 9 * * MON", "At cron schedule \"0 9 * * MON\"")]
    public void Describe_covers_the_common_shapes_and_falls_back_to_the_raw_expression(string cron, string expected)
        => Parser.Describe(cron).ShouldBe(expected);

    [Fact]
    public void Describe_rejects_an_invalid_expression() => Should.Throw<ArgumentException>(() => Parser.Describe("0 25 * * *"));
}
