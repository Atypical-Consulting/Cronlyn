using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Specs.Steps.Shared;

/// <summary>Shared: LLM and agent setup used by several AI features. See STEPS.md.</summary>
[Binding]
public sealed class AgentSteps(CronlynTestContext context)
{
    [Given(@"^an IChatClient is registered for the model alias ""([^""]+)""$")]
    public void GivenAnIChatClientIsRegistered(string alias)
    {
        var client = context.ChatClient ??= new ScriptedChatClient();
        context.ServiceConfiguration.Add(services => services.AddKeyedChatClient(alias, client));
        context.ConfigureAI(ai => ai.AddModel(alias, chatClientKey: alias));
    }

    [Given(@"^no IChatClient is configured$")]
    public void GivenNoIChatClientIsConfigured() => Assert.Null(context.ChatClient);

    [Given(@"^the agent has the permission ""([^""]+)""$")]
    public void GivenTheAgentHasThePermission(string permission) => context.AgentPermissions.Add(permission);
}
