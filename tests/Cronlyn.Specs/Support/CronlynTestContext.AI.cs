using Cronlyn.AI;

namespace Cronlyn.Specs.Support;

// Owned by the AI work package.
public sealed partial class CronlynTestContext
{
    private readonly List<Action<CronlynAIBuilder>> _aiConfiguration = [];

    /// <summary>The fake chat client, once "an IChatClient is registered ..." ran. Null means no IChatClient is configured.</summary>
    public ScriptedChatClient? ChatClient { get; set; }

    /// <summary>Adds to the single <c>cronlyn.AddAI(...)</c> call made on every node.</summary>
    public void ConfigureAI(Action<CronlynAIBuilder> configure)
    {
        if (_aiConfiguration.Count == 0)
        {
            CronlynConfiguration.Add(cronlyn => cronlyn.AddAI(ai => _aiConfiguration.ForEach(c => c(ai))));
        }

        _aiConfiguration.Add(configure);
    }
}
