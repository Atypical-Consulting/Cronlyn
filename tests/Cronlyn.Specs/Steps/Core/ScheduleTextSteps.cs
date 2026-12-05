using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Specs.Steps.Core;

/// <summary>CORE: NaturalLanguageSchedules.feature and StructuredErrors.feature.</summary>
[Binding]
public sealed class ScheduleTextSteps(CronlynTestContext context)
{
    [Then(@"^the result is cron ""([^""]+)""((?: with time zone ""[^""]+"")?)$")]
    public void ThenTheResultIsCron(string cron, string timeZonePart)
    {
        var result = context.ResultAs<ScheduleParseResult>();
        result.Cron.ShouldBe(cron);
        result.TimeZone.ShouldBe(timeZonePart.Length == 0 ? "UTC" : timeZonePart.Split('"')[1]);
    }

    [Then(@"^the result includes the next (\d+) occurrences for confirmation$")]
    public void ThenTheResultIncludesTheNextOccurrences(int count)
    {
        var result = context.ResultAs<ScheduleParseResult>();
        result.NextOccurrences.Count.ShouldBe(count);
        result.NextOccurrences[0].ShouldBeGreaterThan(context.Clock.GetUtcNow());
        result.NextOccurrences.ShouldBe(result.NextOccurrences.Order());
        var zone = TimeZoneInfo.FindSystemTimeZoneById(result.TimeZone);
        foreach (var o in result.NextOccurrences)
        {
            o.Offset.ShouldBe(zone.GetUtcOffset(o)); // in the schedule's local time
        }
    }

    [Then(@"^a CronlynException is thrown with code ""([^""]+)""$")]
    [Then(@"^parsing fails with code ""([^""]+)""$")]
    public void ThenItFailsWithCode(string code) => context.LastException.ShouldBeOfType<CronlynException>().Code.ShouldBe(code);

    [Then(@"^it has a human message, a suggested fix and the help link ""([^""]+)""$")]
    public void ThenItHasAMessageAFixAndAHelpLink(string link)
    {
        var exception = context.LastException.ShouldBeOfType<CronlynException>();
        exception.Message.ShouldNotBeNullOrWhiteSpace();
        exception.Fix.ShouldNotBeNullOrWhiteSpace();
        exception.HelpLink.ShouldBe(link);
    }

    [Then(@"^the error proposes (\d+) or more precise alternatives$")]
    public void ThenTheErrorProposesAlternatives(int count)
        => context.LastException.ShouldBeOfType<CronlynException>().Alternatives.Count.ShouldBeGreaterThanOrEqualTo(count);

    [Then(@"^the result is the interval ""([^""]+)"" with no cron$")]
    public void ThenTheResultIsTheIntervalWithNoCron(string interval)
    {
        var result = context.ResultAs<ScheduleParseResult>();
        (result.Cron, result.Schedule.Cron).ShouldBe((null, null));
        result.Schedule.Interval.ShouldBe(TimeSpan.Parse(interval, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Then(@"^the result is the interval ""([^""]+)"" starting at (\S+) in time zone ""([^""]+)""$")]
    public void ThenTheResultIsTheIntervalStartingAt(string interval, string start, string timeZone)
    {
        var schedule = context.ResultAs<ScheduleParseResult>().Schedule;
        schedule.Interval.ShouldBe(TimeSpan.Parse(interval, System.Globalization.CultureInfo.InvariantCulture));
        var expected = CronlynTestContext.ParseTime(start);
        schedule.StartAt.ShouldBe(expected);
        schedule.StartAt!.Value.Offset.ShouldBe(expected.Offset);
        (schedule.TimeZone ?? "UTC").ShouldBe(timeZone);
    }

    [When(@"^I describe the schedule with the interval ""([^""]+)""$")]
    public async Task WhenIDescribeTheInterval(string interval)
    {
        var node = await context.EnsureStartedAsync();
        context.LastResult = node.Services.GetRequiredService<IScheduleParser>().Describe(
            new RecurringSchedule { Interval = TimeSpan.Parse(interval, System.Globalization.CultureInfo.InvariantCulture) });
    }

    [When(@"^I describe the cron ""([^""]+)""$")]
    public async Task WhenIDescribeTheCron(string cron)
    {
        var node = await context.EnsureStartedAsync();
        context.LastResult = node.Services.GetRequiredService<IScheduleParser>().Describe(cron);
    }

    [Then(@"^the description is ""([^""]+)""$")]
    public void ThenTheDescriptionIs(string description) => context.ResultAs<string>().ShouldBe(description);
}
