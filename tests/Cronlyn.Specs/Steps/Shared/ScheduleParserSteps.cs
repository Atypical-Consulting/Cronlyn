using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Specs.Steps.Shared;

/// <summary>Shared: natural-language schedule parsing (result or exception kept in the context). See STEPS.md.</summary>
[Binding]
public sealed class ScheduleParserSteps(CronlynTestContext context)
{
    [When(@"^I parse the schedule ""([^""]+)""$")]
    public async Task WhenIParseTheSchedule(string text)
    {
        var node = await context.EnsureStartedAsync();
        var parser = node.Services.GetRequiredService<IScheduleParser>();
        try
        {
            context.LastResult = await parser.ParseAsync(text);
            context.LastException = null;
        }
        catch (Exception exception)
        {
            context.LastException = exception;
        }
    }
}
