using Cronlyn.Engine;
using Microsoft.Extensions.Time.Testing;

namespace Cronlyn.Properties;

/// <summary>The rule-based natural-language parser of docs/scheduling.md, against the cron describer and the cron engine.</summary>
public class ScheduleParserProperties
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);
    private static readonly string[] Days = ["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"];

    private static readonly RuleBasedScheduleParser Parser = new(new FakeTimeProvider(Now));

    /// <summary>A time of day as a phrase, with its hour and minute.</summary>
    private static readonly Gen<(string Text, int Hour, int Minute)> Times = Gen.OneOf(
        Gen.Select(Gen.Int[0, 23], Gen.Int[0, 59], (h, m) => ($"{h}:{m:00}", h, m)),
        Gen.Select(Gen.Int[0, 23], Gen.Int[0, 59], (h, m) => ($"{h:00}:{m:00}", h, m)),
        Gen.Select(Gen.Int[1, 12], Gen.Bool, (h, pm) => ($"{h}{(pm ? "pm" : "am")}", h % 12 + (pm ? 12 : 0), 0)),
        Gen.Select(Gen.Int[1, 12], Gen.Int[0, 59], Gen.Bool, (h, m, pm) => ($"{h}:{m:00} {(pm ? "PM" : "am")}", h % 12 + (pm ? 12 : 0), m)),
        Gen.OneOf(Gen.Const(("noon", 12, 0)), Gen.Const(("midnight", 0, 0))));

    /// <summary>A phrase the rules recognize, with the cron it means and how <see cref="RuleBasedScheduleParser.Describe(string)"/> says that cron.</summary>
    private static readonly Gen<(string Phrase, string Cron, string Description)> Phrases = Gen.OneOf(
        Gen.OneOf(2, 3, 4, 5, 6, 10, 12, 15, 20, 30).Select(n => ($"every {n} seconds", $"*/{n} * * * * *", $"Every {n} seconds")),
        Gen.Const(("every second", "* * * * * *", "Every second")),
        Gen.OneOf(2, 3, 4, 5, 6, 10, 12, 15, 20, 30).Select(n => ($"every {n} minutes", $"*/{n} * * * *", $"Every {n} minutes")),
        Gen.Const(("every minute", "* * * * *", "Every minute")),
        Gen.OneOf(2, 3, 4, 6, 8, 12).Select(n => ($"every {n} hours", $"0 */{n} * * *", $"Every {n} hours")),
        Gen.OneOf(Gen.Const(("hourly", "0 * * * *", "Every hour")), Gen.Const(("every hour", "0 * * * *", "Every hour"))),
        Gen.Select(Gen.OneOf("every day", "each day", "daily", "every day"), Times,
            (day, t) => ($"{day} at {t.Text}", $"{t.Minute} {t.Hour} * * *", $"Every day at {t.Hour:00}:{t.Minute:00}")),
        Gen.Select(Gen.OneOf("every weekday", "on weekday", "each weekday"), Times,
            (day, t) => ($"{day} at {t.Text}", $"{t.Minute} {t.Hour} * * 1-5", $"Every weekday at {t.Hour:00}:{t.Minute:00}")),
        Times.Select(t => ($"every weekend at {t.Text}", $"{t.Minute} {t.Hour} * * 0,6", $"Every Saturday and Sunday at {t.Hour:00}:{t.Minute:00}")),
        Gen.Select(Gen.Int[0, 6], Gen.Int[0, 6], Gen.Bool, Times, (a, b, plural, t) =>
        {
            var days = a == b ? [a] : new[] { a, b };
            var names = string.Join(" and ", days.Select(d => Days[d] + (plural ? "s" : "")));
            return ($"every {names} at {t.Text}", $"{t.Minute} {t.Hour} * * {string.Join(",", days)}",
                $"Every {(days.Order().SequenceEqual([0, 6]) ? "Saturday and Sunday" : string.Join(" and ", days.Select(d => Days[d])))} at {t.Hour:00}:{t.Minute:00}");
        }),
        Gen.Select(Gen.Int[1, 31], Gen.OneOf("st", "nd", "rd", "th", ""), Gen.Bool, Times, (d, suffix, form, t) =>
            (form ? $"every month on the {d}{suffix} at {t.Text}" : $"on the {d}{suffix} of every month at {t.Text}",
                $"{t.Minute} {t.Hour} {d} * *", $"Every month on day {d} at {t.Hour:00}:{t.Minute:00}")),
        Gen.Const(("monthly", "0 0 1 * *", "Every month on day 1 at 00:00")),
        Gen.Const(("every day", "0 0 * * *", "Every day at 00:00")));

    private static readonly Gen<(string Suffix, string Zone)> TimeZones = Gen.OneOf(
        Gen.Const(("", "UTC")),
        Gen.Const((" UTC", "UTC")),
        Gen.Const((" gmt", "UTC")),
        Gen.Const((" UTC time", "UTC")),
        Gen.Const((" Brussels time", "Europe/Brussels")),
        Gen.Const((" new york time", "America/New_York")),
        Gen.Const((" Los Angeles time", "America/Los_Angeles")),
        Gen.Const((" in Europe/Paris", "Europe/Paris")),
        Gen.Const((" america/new_york", "America/New_York")),
        Gen.Const((" Tokyo time", "Asia/Tokyo")));

    private static string Parse(string phrase)
        => Parser.ParseAsync(phrase).GetAwaiter().GetResult().Cron ?? throw new InvalidOperationException($"\"{phrase}\" parsed to an interval, not a cron.");

    private static CronlynException Fails(string phrase) => Should.Throw<CronlynException>(() => Parser.ParseAsync(phrase).GetAwaiter().GetResult());

    [Fact]
    public void A_recognized_phrase_gives_its_cron_its_zone_and_the_next_5_occurrences() =>
        Gen.Select(Phrases, TimeZones).Sample((phrase, zone) =>
        {
            var result = Parser.ParseAsync(phrase.Phrase + zone.Suffix).GetAwaiter().GetResult();
            result.Cron.ShouldBe(phrase.Cron);
            result.TimeZone.ShouldBe(zone.Zone);
            result.NextOccurrences.ShouldBe(CronSchedule.Parse(phrase.Cron, zone.Zone).NextOccurrences(Now, 5));
            result.NextOccurrences.Count.ShouldBe(5);
            (result.NextOccurrences[0] > Now).ShouldBeTrue();
        });

    [Fact]
    public void Describe_says_in_words_what_the_phrase_meant() =>
        Phrases.Sample(phrase => Parser.Describe(Parse(phrase.Phrase)).ShouldBe(phrase.Description));

    [Fact]
    public void Parsing_a_description_gives_back_a_cron_with_the_same_description() =>
        Phrases.Where(p => !p.Description.StartsWith("Every month", StringComparison.Ordinal)).Sample(phrase =>
        {
            var description = Parser.Describe(phrase.Cron);
            Parser.Describe(Parse(description)).ShouldBe(description);
        });

    [Fact]
    public void Case_extra_spaces_and_a_final_period_do_not_matter() =>
        Gen.Select(Phrases, Gen.Int.Array[1, 50], Gen.Bool).Sample((phrase, noise, period) =>
        {
            var text = string.Concat(phrase.Phrase.Select((c, i) => noise[i % noise.Length] % 3 == 0 ? char.ToUpperInvariant(c) : c))
                .Replace(" ", noise[0] % 2 == 0 ? "  " : " \t ", StringComparison.Ordinal);
            (Parse($"  {text}{(period ? "." : "")} ")).ShouldBe(phrase.Cron);
        });

    [Fact]
    public void An_ambiguous_phrase_proposes_precise_alternatives_anywhere_in_the_text() =>
        Gen.Select(
                Gen.OneOf("twice a month", "twice a week", "twice a day", "biweekly", "bimonthly", "fortnightly", "every other day", "every other week", "a few times a day", "several times a day"),
                Gen.OneOf("", "run it ", "please, "), Gen.OneOf("", " at 9am", " Brussels time"), Gen.Bool)
            .Sample((ambiguous, prefix, suffix, upper) =>
            {
                var text = prefix + (upper ? ambiguous.ToUpperInvariant() : ambiguous) + suffix;
                var error = Fails(text);
                error.Code.ShouldBe(CronlynErrorCodes.ScheduleAmbiguous);
                error.Message.ShouldContain(text);
                (error.Alternatives.Count >= 2).ShouldBeTrue();
                foreach (var alternative in error.Alternatives)
                {
                    alternative.ShouldEndWith(")");
                    var cron = alternative[(alternative.LastIndexOf('(', StringComparison.Ordinal) + 1)..^1];
                    (CronSchedule.Parse(cron, null).Next(Now)).ShouldNotBeNull();
                    error.Message.ShouldContain(alternative);
                }

                var first = error.Alternatives[0];
                error.Fix.ShouldContain($"\"{first[..first.IndexOf(" (", StringComparison.Ordinal)]}\"");
                error.HelpLink.ShouldBe($"https://cronlyn.dev/errors/{CronlynErrorCodes.ScheduleAmbiguous}");
            });

    [Fact]
    public void A_phrase_the_rules_do_not_know_is_unrecognized() =>
        Gen.OneOf(
                Gen.String[Gen.Char["xyzq "], 1, 30].Where(s => !string.IsNullOrWhiteSpace(s)),
                Gen.OneOf(
                    "every day at 25:00", "every day at 13pm", "every day at 0am", "every day at 9:60", "every month on the 32nd",
                    "every month on the 0th", "whenever possible", "every fortnight-ish", "at dawn", "every 5 parsecs", "every day at", "every",
                    "every monday at teatime", "every 1.5 hours", "every -5 minutes", "every day at 9 o'clock", "every month at noon on the 3rd"))
            .Sample(text =>
            {
                var error = Fails(text);
                error.Code.ShouldBe(CronlynErrorCodes.ScheduleUnrecognized);
                error.Message.ShouldContain(text);
                error.Alternatives.ShouldBeEmpty();
                error.Fix.ShouldContain("cron expression");
            });

    /// <summary>"every N seconds|minutes|hours" is accepted only when its occurrences really are N apart, around the clock.</summary>
    [Fact]
    public void An_interval_is_accepted_only_when_every_gap_is_that_interval() =>
        Gen.Select(Gen.Int[0, 130], Gen.OneOf(("seconds", 1), ("minutes", 60), ("hours", 3600))).Sample((n, unit) =>
        {
            var phrase = $"every {n} {unit.Item1}";
            ScheduleParseResult result;
            try
            {
                result = Parser.ParseAsync(phrase).GetAwaiter().GetResult();
            }
            catch (CronlynException e)
            {
                e.Code.ShouldBe(CronlynErrorCodes.ScheduleUnrecognized, phrase);
                return;
            }

            if (result.Cron is null)
            {
                // An interval cron cannot express is kept as an interval: its gap is the interval itself.
                result.Schedule.Interval.ShouldBe(TimeSpan.FromSeconds(n * unit.Item2), phrase);
                return;
            }

            var day = CronSchedule.Parse(result.Cron, result.TimeZone).Between(Now, Now.AddDays(1), 100_000);
            day.Zip(day.Skip(1)).ShouldAllBe(pair => pair.Second - pair.First == TimeSpan.FromSeconds(n * unit.Item2), phrase);
        });
}
