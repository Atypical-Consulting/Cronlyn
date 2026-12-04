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
        Assert.Equal(cron, result.Cron);
        Assert.Equal(timeZonePart.Length == 0 ? "UTC" : timeZonePart.Split('"')[1], result.TimeZone);
    }

    [Then(@"^the result includes the next (\d+) occurrences for confirmation$")]
    public void ThenTheResultIncludesTheNextOccurrences(int count)
    {
        var result = context.ResultAs<ScheduleParseResult>();
        Assert.Equal(count, result.NextOccurrences.Count);
        Assert.True(result.NextOccurrences[0] > context.Clock.GetUtcNow());
        Assert.Equal(result.NextOccurrences.Order(), result.NextOccurrences);
        var zone = TimeZoneInfo.FindSystemTimeZoneById(result.TimeZone);
        Assert.All(result.NextOccurrences, o => Assert.Equal(zone.GetUtcOffset(o), o.Offset)); // in the schedule's local time
    }

    [Then(@"^a CronlynException is thrown with code ""([^""]+)""$")]
    [Then(@"^parsing fails with code ""([^""]+)""$")]
    public void ThenItFailsWithCode(string code) => Assert.Equal(code, Assert.IsType<CronlynException>(context.LastException).Code);

    [Then(@"^it has a human message, a suggested fix and the help link ""([^""]+)""$")]
    public void ThenItHasAMessageAFixAndAHelpLink(string link)
    {
        var exception = Assert.IsType<CronlynException>(context.LastException);
        Assert.False(string.IsNullOrWhiteSpace(exception.Message));
        Assert.False(string.IsNullOrWhiteSpace(exception.Fix));
        Assert.Equal(link, exception.HelpLink);
    }

    [Then(@"^the error proposes (\d+) or more precise alternatives$")]
    public void ThenTheErrorProposesAlternatives(int count)
        => Assert.True(Assert.IsType<CronlynException>(context.LastException).Alternatives.Count >= count);

    [When(@"^I describe the cron ""([^""]+)""$")]
    public async Task WhenIDescribeTheCron(string cron)
    {
        var node = await context.EnsureStartedAsync();
        context.LastResult = node.Services.GetRequiredService<IScheduleParser>().Describe(cron);
    }

    [Then(@"^the description is ""([^""]+)""$")]
    public void ThenTheDescriptionIs(string description) => Assert.Equal(description, context.ResultAs<string>());
}
