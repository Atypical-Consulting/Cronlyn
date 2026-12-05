using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using Cronlyn.Engine;
using Cronlyn.Testing;

namespace Cronlyn.Specs.Support;

/// <summary>A post an alert channel received.</summary>
public sealed record FakePost(Uri Url, string Body, IReadOnlyDictionary<string, string> Headers, DateTimeOffset At);

/// <summary>
/// Fake alert endpoints, shared by every node: replaces <see cref="AlertTransport"/> so posts never leave the process. Each URL answers 200
/// unless <see cref="Answer"/> holds a script for it. Register with <c>services.Replace(ServiceDescriptor.Singleton&lt;AlertTransport&gt;(fake))</c>.
/// </summary>
/// <remarks>
/// A real <see cref="SocketsHttpHandler"/> emits .NET's HTTP client span; this handler replaces it, so it emits the same span itself
/// (source <c>System.Net.Http</c>, activity <c>System.Net.Http.HttpRequestOut</c>, child of <see cref="Activity.Current"/>, tag <c>url.full</c>),
/// honouring the listeners' sampling decision.
/// </remarks>
/// <param name="clock">The scenario's clock, read at each post (the scenario may replace its clock before the nodes start).</param>
internal sealed class FakeAlertEndpoints(Func<TimeProvider> clock) : AlertTransport
{
    private static readonly ActivitySource HttpClientSource = new("System.Net.Http");

    public FakeAlertEndpoints(TimeProvider clock)
        : this(() => clock)
    {
    }

    /// <summary>Every post, in the order received (a post that never got an answer included).</summary>
    public ConcurrentQueue<FakePost> Posts { get; } = new();

    /// <summary>Per URL: given the 1-based number of the post to that URL, the response, or null to never answer (until cancelled).</summary>
    public ConcurrentDictionary<Uri, Func<int, HttpResponseMessage?>> Answer { get; } = new();

    public IReadOnlyList<FakePost> To(Uri url) => [.. Posts.Where(p => p.Url == url)];

    public override HttpMessageHandler CreateHandler() => new Handler(this);

    private sealed class Handler(FakeAlertEndpoints endpoints) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!;
            using var activity = HttpClientSource.StartActivity("System.Net.Http.HttpRequestOut", ActivityKind.Client);
            if (activity is { IsAllDataRequested: true })
            {
                activity.SetTag("http.request.method", request.Method.Method);
                activity.SetTag("url.full", url.GetLeftPart(UriPartial.Path)); // .NET redacts the query string, not the path
            }

            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
            var clock = endpoints._clock();
            endpoints.Posts.Enqueue(new FakePost(url, body, headers, clock.GetUtcNow()));
            (clock as TestClock)?.Pulse(); // a step waiting for this post checks again
            var count = endpoints.To(url).Count;
            if (!endpoints.Answer.TryGetValue(url, out var answer))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request };
            }

            if (answer(count) is { } response)
            {
                response.RequestMessage = request;
                activity?.SetTag("http.response.status_code", (int)response.StatusCode);
                return response;
            }

            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new OperationCanceledException(cancellationToken);
        }
    }

    private readonly Func<TimeProvider> _clock = clock;
}
