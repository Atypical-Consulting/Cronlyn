using System.ClientModel;
using System.ClientModel.Primitives;
using System.Collections.Concurrent;
using Cronlyn.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Cronlyn.Specs.Steps.AI;

public sealed record TicketPayload(string TenantId, int TicketId, string Text);

public sealed record TicketSummary(string Title, string Category, string[] ActionItems);

/// <summary>The "summarize-ticket" job of the LLM scenarios. What <c>HandleOutputAsync</c> does is set per scenario through <see cref="LlmTestHooks"/>.</summary>
public sealed class SummarizeTicketJob(LlmTestHooks hooks) : LlmJob<TicketPayload, TicketSummary>
{
    protected override IEnumerable<ChatMessage> BuildPrompt(TicketPayload payload) =>
    [
        new(ChatRole.System, "Summarize the support ticket. Use one of: billing, bug, question."),
        new(ChatRole.User, payload.Text),
    ];

    protected override Task HandleOutputAsync(TicketPayload payload, TicketSummary output, CancellationToken cancellationToken)
        => hooks.HandleOutputAsync(output);
}

/// <summary>The "classify-feedback" job of the dashboard's LLM usage scenarios: a second LLM job, on its own model alias.</summary>
public sealed class ClassifyFeedbackJob : LlmJob<TicketPayload, TicketSummary>
{
    protected override IEnumerable<ChatMessage> BuildPrompt(TicketPayload payload) =>
    [
        new(ChatRole.System, "Classify the customer feedback. Use one of: billing, bug, question."),
        new(ChatRole.User, payload.Text),
    ];

    protected override Task HandleOutputAsync(TicketPayload payload, TicketSummary output, CancellationToken cancellationToken) => Task.CompletedTask;
}

public sealed class LlmTestHooks
{
    private int _failures;

    public ConcurrentQueue<TicketSummary> Outputs { get; } = new();

    /// <summary>The next <paramref name="times"/> calls of <c>HandleOutputAsync</c> throw, after the output was stored.</summary>
    public void FailHandleOutput(int times) => _failures = times;

    internal Task HandleOutputAsync(TicketSummary output)
    {
        Outputs.Enqueue(output);
        return Interlocked.Decrement(ref _failures) >= 0
            ? Task.FromException(new InvalidOperationException("Simulated failure after the model's output arrived."))
            : Task.CompletedTask;
    }
}

public sealed record ReportPayload(string Region, int Year, int Month);

public sealed class GenerateReportJob : IJob<ReportPayload>
{
    public Task ExecuteAsync(ReportPayload payload, JobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
}

public sealed record OrderPayload(int OrderId);

/// <summary>A job registered without <c>AllowAsTool</c>.</summary>
public sealed class ChargeOrderJob : IJob<OrderPayload>
{
    public Task ExecuteAsync(OrderPayload payload, JobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>Provider errors as the SDKs throw them.</summary>
public static class ProviderErrors
{
    /// <summary>HTTP 429 as the OpenAI and Azure SDKs report it: a <see cref="ClientResultException"/> whose response carries <c>Retry-After</c>.</summary>
    public static Exception TooManyRequests(int retryAfterSeconds)
        => TooManyRequests(retryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>HTTP 429 with a raw <c>Retry-After</c> value: seconds or an HTTP date.</summary>
    public static Exception TooManyRequests(string retryAfter)
        => new ClientResultException("429 Too Many Requests", new FakeResponse(429, ("Retry-After", retryAfter)));

    /// <summary>HTTP 429 without <c>Retry-After</c>: the retry policy sets the delay.</summary>
    public static Exception TooManyRequests() => new ClientResultException("429 Too Many Requests", new FakeResponse(429));

    public static Exception Unavailable() => new HttpRequestException("503 Service Unavailable", null, System.Net.HttpStatusCode.ServiceUnavailable);

    private sealed class FakeResponse(int status, params (string Name, string Value)[] headers) : PipelineResponse
    {
        public override int Status => status;
        public override string ReasonPhrase => "Too Many Requests";
        public override Stream? ContentStream { get; set; }
        public override BinaryData Content => BinaryData.Empty;
        protected override PipelineResponseHeaders HeadersCore { get; } = new FakeHeaders(headers);
        public override BinaryData BufferContent(CancellationToken cancellationToken = default) => BinaryData.Empty;
        public override ValueTask<BinaryData> BufferContentAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(BinaryData.Empty);
        public override void Dispose()
        {
        }
    }

    private sealed class FakeHeaders((string Name, string Value)[] headers) : PipelineResponseHeaders
    {
        public override bool TryGetValue(string name, out string? value)
        {
            value = headers.FirstOrDefault(h => string.Equals(h.Name, name, StringComparison.OrdinalIgnoreCase)).Value;
            return value is not null;
        }

        public override bool TryGetValues(string name, out IEnumerable<string>? values)
        {
            values = TryGetValue(name, out var value) ? [value!] : null;
            return values is not null;
        }

        public override IEnumerator<KeyValuePair<string, string>> GetEnumerator()
            => headers.Select(h => new KeyValuePair<string, string>(h.Name, h.Value)).GetEnumerator();
    }
}

/// <summary>Keeps every log entry written on the nodes.</summary>
public sealed class LogRecorder : ILoggerProvider
{
    public ConcurrentQueue<CapturedLog> Entries { get; } = new();

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void Dispose()
    {
    }

    private sealed class Logger(LogRecorder provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => provider.Entries.Enqueue(new CapturedLog(category, logLevel, eventId, formatter(state, exception)));
    }
}

public sealed record CapturedLog(string Category, LogLevel Level, EventId EventId, string Message);
