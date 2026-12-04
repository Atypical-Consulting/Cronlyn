using System.Diagnostics.CodeAnalysis;
using Cronlyn.AI;
using Cronlyn.Storage;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn;

/// <summary>Registers Cronlyn.AI (<c>AddAI</c>), hands jobs to an LLM as tools, and adds the LLM settings of a job registration.</summary>
public static class CronlynAIExtensions
{
    /// <summary>Adds LLM jobs, and the LLM fallbacks of <see cref="IScheduleParser"/> and <see cref="IFailureExplainer"/> (with a <c>default</c> model).</summary>
    public static CronlynBuilder AddAI(this CronlynBuilder cronlyn, Action<CronlynAIBuilder> configure)
    {
        var ai = new CronlynAIBuilder();
        configure(ai);
        foreach (var limit in ai.CostLimits)
        {
            if (ai.Models.Values.FirstOrDefault(m => m.Price is { } price && price.Currency != limit.Currency) is { } model)
            {
                throw new InvalidOperationException(
                    $"Model '{model.Alias}' is priced in {model.Price!.Currency}, but the cost limit of queue '{limit.Queue}' is in {limit.Currency}.");
            }
        }

        var services = cronlyn.Services;
        services.AddSingleton(ai);
        services.AddSingleton<LlmRuntime>();

        // Registered before AddCronlyn's TryAdd of the rule-based services, so these win; both fall back to the rules without a model.
        services.AddScoped<IFailureExplainer>(sp => new LlmFailureExplainer(
            new RuleBasedFailureExplainer(sp.GetRequiredService<IJobStorage>(), sp.GetRequiredService<SecretRedactor>()),
            sp.GetRequiredService<SecretRedactor>(),
            ai,
            sp));
        services.AddSingleton<IScheduleParser>(sp =>
        {
            var time = sp.GetRequiredService<TimeProvider>();
            var rules = new RuleBasedScheduleParser(time);
            return ai.Models.TryGetValue("default", out var model) && LlmRuntime.ResolveClient(sp, model) is { } client
                ? new LlmScheduleParser(rules, client, model, ai.RecordContent, time, sp.GetRequiredService<SecretRedactor>())
                : rules;
        });

        if (ai.CostLimits.Count > 0)
        {
            cronlyn.UseMiddleware<CostLimitMiddleware>();
        }

        return cronlyn;
    }

    /// <summary>Hands a job type allowed as a tool to an LLM. Its JSON schema matches the payload; calling it enqueues the job and returns the job id.</summary>
    /// <exception cref="CronlynException"><c>CRN-LLM-TOOL-NOT-ALLOWED</c> when the job was not registered with <c>AllowAsTool</c>.</exception>
    public static AIFunction AsAIFunction<TJob>(this IJobScheduler jobs) where TJob : class
    {
        var job = jobs.Registry.Get<TJob>();
        return job.Options.Properties.TryGetValue(Keys.ToolDescription, out var value) && value is string description
            ? new JobFunction<TJob>(jobs, job, description)
            : throw new CronlynException(
                ToolNotAllowed,
                $"Job '{job.Name}' is not allowed as a tool for an LLM.",
                $"Call job.AllowAsTool(\"<what the job does>\") in its registration (cronlyn.Add{typeof(TJob).Name}Job).");
    }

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

        /// <summary>v2: <see cref="LlmJobMode.Batch"/> sends the job's provider calls in provider batches. <see cref="LlmJobMode.Realtime"/> by default.</summary>
        public LlmJobMode Mode
        {
            get => job.Properties.TryGetValue(Keys.Mode, out var value) && value is LlmJobMode mode ? mode : LlmJobMode.Realtime;
            set => job.Properties[Keys.Mode] = value;
        }

        /// <summary>v2: in <see cref="LlmJobMode.Batch"/>, how long requests are collected before the batch is sent (windows aligned on the UTC clock). 10 minutes by default.</summary>
        public TimeSpan BatchWindow
        {
            get => job.Properties.TryGetValue(Keys.BatchWindow, out var value) && value is TimeSpan window ? window : TimeSpan.FromMinutes(10);
            set => job.Properties[Keys.BatchWindow] = value;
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
    [SuppressMessage("Design", "CA1034:Nested types should not be visible", Justification = "CronlynAIExtensions.Keys is the documented, shipped name of these constants.")]
    public static class Keys
    {
        /// <summary>The key of <c>job.Model</c>.</summary>
        public const string Model = "Cronlyn.AI.Model";
        /// <summary>The key of <c>job.TokenBudget</c>.</summary>
        public const string TokenBudget = "Cronlyn.AI.TokenBudget";
        /// <summary>The key of <c>job.StructuredOutputRetries</c>.</summary>
        public const string StructuredOutputRetries = "Cronlyn.AI.StructuredOutputRetries";
        /// <summary>The key of the description given by <c>job.AllowAsTool</c>; its presence allows the job as a tool.</summary>
        public const string ToolDescription = "Cronlyn.AI.ToolDescription";
        /// <summary>The key of the payload-to-key function given by <c>job.RateLimitKey</c>.</summary>
        public const string RateLimitKey = "Cronlyn.AI.RateLimitKey";
        /// <summary>The key of <c>job.Mode</c> (v2).</summary>
        public const string Mode = "Cronlyn.AI.Mode";
        /// <summary>The key of <c>job.BatchWindow</c> (v2).</summary>
        public const string BatchWindow = "Cronlyn.AI.BatchWindow";
    }

    /// <summary>The error code of <see cref="AsAIFunction{TJob}"/> for a job not allowed as a tool.</summary>
    public const string ToolNotAllowed = "CRN-LLM-TOOL-NOT-ALLOWED";
}
