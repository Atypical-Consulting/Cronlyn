using System.Text.Json;
using Cronlyn.AI;
using Cronlyn.Specs.Steps.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Specs.Support;

// Owned by the AI work package.
public sealed partial class CronlynTestContext
{
    public const string SummarizeTicketJobName = "summarize-ticket";
    public const string ClassifyFeedbackJobName = "classify-feedback";

    /// <summary>A valid <see cref="TicketSummary"/> answer.</summary>
    public static readonly string ValidSummaryJson = JsonSerializer.Serialize(
        new TicketSummary("Refund not received", "billing", ["Refund order 981"]), JsonSerializerOptions.Web);

    private readonly List<Action<CronlynAIBuilder>> _aiConfiguration = [];
    private readonly List<Action<JobBuilder<TicketPayload>>> _summarizeTicket = [];
    private int _ticketCount;

    /// <summary>The fake chat client, once "an IChatClient is registered ..." ran. Null means no IChatClient is configured.</summary>
    public ScriptedChatClient? ChatClient { get; set; }

    /// <summary>What the "summarize-ticket" job does with the model's output.</summary>
    public LlmTestHooks LlmHooks { get; } = new();

    /// <summary>Adds to the single <c>cronlyn.AddAI(...)</c> call made on every node.</summary>
    public void ConfigureAI(Action<CronlynAIBuilder> configure)
    {
        if (_aiConfiguration.Count == 0)
        {
            CronlynConfiguration.Add(cronlyn => cronlyn.AddAI(ai => _aiConfiguration.ForEach(c => c(ai))));
        }

        _aiConfiguration.Add(configure);
    }

    /// <summary>Gives the MCP host (a separate app) the scenario's AI configuration and chat client, so <c>explain_failure</c> uses the LLM when one is configured.</summary>
    internal void ApplyAIToMcpHost(CronlynBuilder cronlyn)
    {
        if (_aiConfiguration.Count == 0)
        {
            return;
        }

        if (ChatClient is { } client)
        {
            cronlyn.Services.AddKeyedChatClient("default", client);
        }

        cronlyn.AddAI(ai => _aiConfiguration.ForEach(c => c(ai)));
    }

    /// <summary>Registers <see cref="ChatClient"/> for the <c>default</c> model alias, as "an IChatClient is registered ..." does, unless one already is.</summary>
    public ScriptedChatClient EnsureDefaultChatClient()
    {
        if (ChatClient is null)
        {
            if (IsStarted)
            {
                throw new InvalidOperationException("The chat client must be registered before the nodes start.");
            }

            var client = ChatClient = new ScriptedChatClient();
            ServiceConfiguration.Add(services => services.AddKeyedChatClient("default", client));
            ConfigureAI(ai => ai.AddModel("default", chatClientKey: "default"));
        }

        return ChatClient;
    }

    /// <summary>Registers the "summarize-ticket" LLM job (with the default chat client, answering a valid summary). Calling it again adds configuration.</summary>
    public void RegisterSummarizeTicket(Action<JobBuilder<TicketPayload>>? configure = null)
    {
        if (_summarizeTicket.Count == 0)
        {
            EnsureDefaultChatClient().Default = (_, _) => ScriptedChatClient.Respond(ValidSummaryJson);
            ServiceConfiguration.Add(services => services.AddSingleton(LlmHooks));
            CronlynConfiguration.Add(cronlyn => cronlyn.AddJob<SummarizeTicketJob, TicketPayload, TicketSummary>(
                SummarizeTicketJobName, job => _summarizeTicket.ForEach(c => c(job))));
        }

        _summarizeTicket.Add(configure ?? (_ => { }));
    }

    /// <summary>Enqueues a "summarize-ticket" job and remembers its id. Does not wait.</summary>
    public async Task<JobId> EnqueueTicketAsync(string tenant = "acme")
    {
        await EnsureStartedAsync();
        var number = Interlocked.Increment(ref _ticketCount);
        var id = await Scheduler.EnqueueAsync<SummarizeTicketJob>(new TicketPayload(tenant, number, $"Ticket {number} from tenant {tenant}: my refund has not arrived."));
        LastJobId = id;
        return id;
    }

    public async Task<JobExecution> GetJobOrThrowAsync(JobId id)
        => await Scheduler.GetJobAsync(id) ?? throw new InvalidOperationException($"Job {id} not found.");

    /// <summary>Registers the "classify-feedback" LLM job on the model alias <paramref name="alias"/>, served by the default chat client.</summary>
    public void RegisterClassifyFeedback(string alias)
    {
        EnsureDefaultChatClient();
        ConfigureAI(ai => ai.AddModel(alias, chatClientKey: "default"));
        CronlynConfiguration.Add(cronlyn => cronlyn.AddJob<ClassifyFeedbackJob, TicketPayload, TicketSummary>(ClassifyFeedbackJobName, job => job.Model = alias));
    }

    /// <summary>Enqueues a "classify-feedback" job and remembers its id. Does not wait.</summary>
    public async Task<JobId> EnqueueFeedbackAsync()
    {
        await EnsureStartedAsync();
        var number = Interlocked.Increment(ref _ticketCount);
        var id = await Scheduler.EnqueueAsync<ClassifyFeedbackJob>(new TicketPayload("acme", number, $"Feedback {number}: the export is slow."));
        LastJobId = id;
        return id;
    }
}
