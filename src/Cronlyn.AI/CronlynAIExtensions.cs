using Cronlyn.AI;
using Microsoft.Extensions.AI;

namespace Cronlyn;

public static class CronlynAIExtensions
{
    /// <summary>Adds LLM jobs, and the LLM fallbacks of <see cref="IScheduleParser"/> and <see cref="IFailureExplainer"/> (with a <c>default</c> model).</summary>
    public static CronlynBuilder AddAI(this CronlynBuilder cronlyn, Action<CronlynAIBuilder> configure) => throw new NotImplementedException();

    /// <summary>Hands a job type allowed as a tool to an LLM. Its JSON schema matches the payload; calling it enqueues the job and returns the job id.</summary>
    public static AIFunction AsAIFunction<TJob>(this IJobScheduler jobs) where TJob : class => throw new NotImplementedException();

    extension(JobBuilder job)
    {
        /// <summary>The model alias; <c>default</c> when not set.</summary>
        public string? Model
        {
            get => job.Properties.TryGetValue(Keys.Model, out var value) ? (string?)value : null;
            set => job.Properties[Keys.Model] = value;
        }

        /// <summary>Input and output tokens of all calls of one execution; reaching it dead-letters with <c>CRN-LLM-BUDGET-EXCEEDED</c>.</summary>
        public int? TokenBudget
        {
            get => job.Properties.TryGetValue(Keys.TokenBudget, out var value) ? (int?)value : null;
            set => job.Properties[Keys.TokenBudget] = value;
        }

        /// <summary>Calls retried within the same execution when the output does not match the schema. 2 by default.</summary>
        public int StructuredOutputRetries
        {
            get => job.Properties.TryGetValue(Keys.StructuredOutputRetries, out var value) && value is int retries ? retries : 2;
            set => job.Properties[Keys.StructuredOutputRetries] = value;
        }

        /// <summary>Allows the job type to be handed to an LLM as a tool, with this description.</summary>
        public JobBuilder AllowAsTool(string description)
        {
            job.Properties[Keys.ToolDescription] = description;
            return job;
        }
    }

    extension<TPayload>(JobBuilder<TPayload> job)
    {
        /// <summary>Applies the model's tokens-per-minute limit per key (for example per tenant).</summary>
        public JobBuilder<TPayload> RateLimitKey(Func<TPayload, string> key)
        {
            job.Properties[Keys.RateLimitKey] = (Func<object?, string>)(payload => key((TPayload)payload!));
            return job;
        }
    }

    /// <summary>Keys of <see cref="JobBuilder.Properties"/> owned by Cronlyn.AI.</summary>
    public static class Keys
    {
        public const string Model = "Cronlyn.AI.Model";
        public const string TokenBudget = "Cronlyn.AI.TokenBudget";
        public const string StructuredOutputRetries = "Cronlyn.AI.StructuredOutputRetries";
        public const string ToolDescription = "Cronlyn.AI.ToolDescription";
        public const string RateLimitKey = "Cronlyn.AI.RateLimitKey";
    }
}
