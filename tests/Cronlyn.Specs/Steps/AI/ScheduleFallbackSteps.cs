using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Cronlyn.Specs.Steps.AI;

/// <summary>NaturalLanguageSchedules.feature, LLM fallback: the model's answer is scripted; the shared parse step and CORE's result steps do the rest.</summary>
[Binding]
public sealed class ScheduleFallbackSteps(CronlynTestContext context)
{
    [Given(@"^the model translates ""([^""]+)"" to cron ""([^""]+)""$")]
    public void GivenTheModelTranslates(string phrase, string cron)
    {
        var client = context.ChatClient ?? throw new InvalidOperationException("No chat client in this scenario.");
        client.Then((messages, _) =>
        {
            Assert.Equal(phrase, messages.Last(m => m.Role == ChatRole.User).Text);
            return ScriptedChatClient.Respond(JsonSerializer.Serialize(new { cron, timeZone = "UTC" }));
        });
    }
}
