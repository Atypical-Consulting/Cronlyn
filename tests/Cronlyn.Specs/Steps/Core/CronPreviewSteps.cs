using System.Text.RegularExpressions;

namespace Cronlyn.Specs.Steps.Core;

/// <summary>CORE: CronPreview.feature. Calls the static <see cref="CronlynCron"/> API; only the H comparison starts an in-memory host.</summary>
[Binding]
public sealed partial class CronPreviewSteps(CronlynTestContext context)
{
    [GeneratedRegex(@"^(?:in ""(?<zone>[^""]+)""|with no time zone) after (?<after>\S+)(?: for the recurring job ""(?<name>[^""]+)"")?$")]
    private static partial Regex Tail();

    private bool _valid;
    private string? _error;
    private IReadOnlyList<DateTimeOffset> _occurrences = [];
    private Exception? _thrown;
    private (string Cron, string? TimeZone, DateTimeOffset After, int Count, string? Name) _preview;

    [Given(@"^an in-memory host where ""([^""]+)"" is registered$")]
    public void GivenAnInMemoryHost(string name) => context.RegisterJob(name);

    [When(@"^I check the cron expression ""([^""]*)"" in the time zone ""([^""]+)""$")]
    public void WhenICheck(string cron, string zone) => _valid = CronlynCron.TryParse(cron, zone, out _error);

    [Then(@"^the expression is valid with no error$")]
    public void ThenValid()
    {
        _valid.ShouldBeTrue(_error);
        _error.ShouldBeNull();
    }

    [Then(@"^the expression is invalid with an error starting with ""([^""]+)""$")]
    public void ThenInvalid(string prefix)
    {
        _valid.ShouldBeFalse();
        _error.ShouldNotBeNull().ShouldStartWith(prefix);
    }

    [When(@"^I preview (\d+) occurrences? of ""([^""]+)"" (.+)$")]
    public void WhenIPreview(int count, string cron, string rest)
    {
        var tail = Tail().Match(rest);
        tail.Success.ShouldBeTrue(rest);
        _preview = (cron, tail.Groups["zone"].Success ? tail.Groups["zone"].Value : null, CronlynTestContext.ParseTime(tail.Groups["after"].Value), count,
            tail.Groups["name"].Success ? tail.Groups["name"].Value : null);
        try
        {
            _occurrences = CronlynCron.GetNextOccurrences(_preview.Cron, _preview.TimeZone, _preview.After, count, _preview.Name);
        }
        catch (Exception exception)
        {
            _thrown = exception;
        }
    }

    [Then(@"^the occurrences (?:are|equal) (\d{4}-.+)$")]
    public void ThenTheOccurrencesAre(string list)
    {
        _thrown.ShouldBeNull();
        var expected = RecurringJobSteps.ParseList(list);
        _occurrences.ShouldBe(expected);
        _occurrences.Select(o => o.Offset).ShouldBe(expected.Select(e => e.Offset));
    }

    [Then(@"^the occurrences equal those IJobScheduler\.GetNextOccurrencesAsync previews for ""([^""]+)"" of ""([^""]+)"" with the same schedule$")]
    public async Task ThenTheOccurrencesEqualTheScheduler(string name, string jobName)
    {
        _thrown.ShouldBeNull();
        context.Clock.SetUtcNow(_preview.After);
        var expected = await (await context.EnsureStartedAsync()).Scheduler.GetNextOccurrencesAsync(
            name, jobName, new RecurringSchedule { Cron = _preview.Cron, TimeZone = _preview.TimeZone }, _preview.Count);
        expected.Count.ShouldBe(_preview.Count);
        _occurrences.ShouldBe(expected);
        _occurrences.Select(o => o.Offset).ShouldBe(expected.Select(e => e.Offset));
    }

    [Then(@"^the preview throws an ArgumentException with the message ""([^""]+)""$")]
    public void ThenThrowsArgument(string message)
    {
        var thrown = _thrown.ShouldBeOfType<ArgumentException>();
        thrown.GetType().ShouldBe(typeof(ArgumentException));
        thrown.Message.ShouldStartWith(message);
    }

    [Then(@"^the preview throws an ArgumentOutOfRangeException naming ""([^""]+)""$")]
    public void ThenThrowsOutOfRange(string parameter)
        => _thrown.ShouldBeOfType<ArgumentOutOfRangeException>().ParamName.ShouldBe(parameter);
}
