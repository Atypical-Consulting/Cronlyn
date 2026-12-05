using System.Collections.Concurrent;
using System.Net;
using Cronlyn.Testing;

namespace Cronlyn.Specs.Support;

/// <summary>A request a <see cref="FakeHttpEndpoint"/> received: request and content headers together, case-insensitive.</summary>
internal sealed record FakeRequest(HttpMethod Method, string Path, string Body, IReadOnlyDictionary<string, string> Headers, DateTimeOffset At);

/// <summary>
/// A fake HTTP endpoint, set as a named client's primary handler
/// (<c>AddHttpClient(name).ConfigurePrimaryHttpMessageHandler(() => endpoint)</c>): requests never leave the process.
/// It answers 200 unless <see cref="Answer"/> scripts otherwise. It emits no telemetry.
/// </summary>
/// <param name="clock">The scenario's clock, read on each request (a Given may replace it before the nodes start).</param>
internal sealed class FakeHttpEndpoint(Func<TimeProvider> clock) : HttpMessageHandler
{
    /// <summary>Every request, in the order received (a request that never got an answer included).</summary>
    public ConcurrentQueue<FakeRequest> Requests { get; } = new();

    /// <summary>Given the 1-based number of the request, a new response, or null to never answer (until the caller cancels).</summary>
    public Func<int, HttpResponseMessage?> Answer { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.OK);

    // The factory may dispose its handler chain when the handler's lifetime ends: HttpMessageHandler keeps no disposed
    // state, so the same instance keeps answering.
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        var headers = request.Headers.Concat(request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())
            .ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
        var time = clock();
        int count;
        lock (Requests)
        {
            Requests.Enqueue(new FakeRequest(request.Method, request.RequestUri!.AbsolutePath, body, headers, time.GetUtcNow()));
            count = Requests.Count;
        }

        (time as TestClock)?.Pulse(); // a step waiting for this request checks again
        if (Answer(count) is { } response)
        {
            response.RequestMessage ??= request; // a scripted answer may carry another request: one a followed redirect sent
            return response;
        }

        // Never answers: waits for the caller's token (the engine's timeout runs on the fake clock).
        await Task.Delay(Timeout.Infinite, cancellationToken);
        throw new OperationCanceledException(cancellationToken);
    }
}
