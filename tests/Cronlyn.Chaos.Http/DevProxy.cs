using System.ClientModel;
using System.ClientModel.Primitives;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OpenAI;

namespace Cronlyn.Chaos.Http;

/// <summary>
/// One Microsoft Dev Proxy for the test run, started from <c>devproxy/devproxyrc.json</c> on a free loopback port. It is never the system
/// proxy and never installs or trusts its certificate (<c>asSystemProxy: false</c>, <c>installCert: false</c>, <c>--no-first-run</c>): only
/// the test's own <see cref="HttpClient"/> sends requests through it, in plain HTTP, so there is no TLS to decrypt.
/// Its JSON Lines output is the record of what the fake provider saw.
/// </summary>
public sealed class DevProxy : IAsyncLifetime
{
    /// <summary>The <c>devproxy</c> executable found on PATH, or null.</summary>
    public static string? Executable { get; } = Environment.GetEnvironmentVariable("PATH")?
        .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        .Select(directory => Path.Combine(directory, OperatingSystem.IsWindows() ? "devproxy.exe" : "devproxy"))
        .FirstOrDefault(File.Exists);

    private const string NotInstalled =
        "Dev Proxy is not on PATH. Install it (macOS: brew tap dotnet/dev-proxy && brew install dev-proxy; see https://aka.ms/devproxy) to run the HTTP chaos tests.";

    private readonly ConcurrentQueue<ProxyEvent> _events = new();
    private readonly ConcurrentQueue<string> _output = new();
    private readonly TaskCompletionSource _listening = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly string _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private Process? _process;
    private string? _api;

    /// <summary>The port Dev Proxy listens on, on 127.0.0.1.</summary>
    public int Port { get; private set; }

    /// <summary>Skips the calling test when Dev Proxy is not installed.</summary>
    public static void SkipUnlessInstalled()
    {
        if (Executable is null)
        {
            throw SkipException.ForSkip(NotInstalled);
        }
    }

    /// <inheritdoc />
    public async ValueTask InitializeAsync()
    {
        if (Executable is null)
        {
            return;
        }

        using (var listener = new TcpListener(IPAddress.Loopback, 0))
        {
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        var start = new ProcessStartInfo(Executable)
        {
            WorkingDirectory = Path.Combine(AppContext.BaseDirectory, "devproxy"),
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            Environment = { ["DEV_PROXY_API_TOKEN"] = _token },
        };
        foreach (var argument in (string[])["--config-file", "devproxyrc.json", "--port", Port.ToString(CultureInfo.InvariantCulture), "--no-first-run", "--no-watch"])
        {
            start.ArgumentList.Add(argument);
        }

        _process = new Process { StartInfo = start, EnableRaisingEvents = true };
        _process.OutputDataReceived += (_, e) => OnLine(e.Data);
        _process.ErrorDataReceived += (_, e) => OnLine(e.Data);
        _process.Exited += (_, _) => _listening.TrySetException(new InvalidOperationException($"Dev Proxy exited before listening:\n{string.Join('\n', _output)}"));
        _process.Start();
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
        await _listening.Task.WaitAsync(TimeSpan.FromMinutes(1));
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_process is null)
        {
            return;
        }

        try
        {
            if (_api is not null && !_process.HasExited)
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                using var stop = new HttpRequestMessage(HttpMethod.Post, $"{_api}/proxy/stopProxy") { Headers = { Authorization = new AuthenticationHeaderValue("Bearer", _token) } };
                await http.SendAsync(stop);
                await _process.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token);
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException)
        {
        }
        finally
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
            }

            _process.Dispose();
        }
    }

    /// <summary>
    /// A chat client for the fake OpenAI-compatible provider at <c>http://{host}/v1</c>, through Dev Proxy, with the real OpenAI SDK.
    /// The SDK's own retries are off (Cronlyn handles 429s itself). <paramref name="wire"/> records the request bodies.
    /// </summary>
    public IChatClient ChatClient(string host, Wire? wire = null, TimeSpan? networkTimeout = null)
    {
        HttpMessageHandler handler = new SocketsHttpHandler { Proxy = new WebProxy($"http://127.0.0.1:{Port}"), UseProxy = true };
        if (wire is not null)
        {
            wire.InnerHandler = handler;
            handler = wire;
        }

        return new OpenAIClient(new ApiKeyCredential("no-key"), new OpenAIClientOptions
        {
            Endpoint = new Uri($"http://{host}/v1"),
            Transport = new HttpClientPipelineTransport(new HttpClient(handler)),
            RetryPolicy = new ClientRetryPolicy(maxRetries: 0),
            NetworkTimeout = networkTimeout ?? TimeSpan.FromSeconds(30),
        }).GetChatClient("mock-gpt").AsIChatClient();
    }

    /// <summary>The events Dev Proxy logged for requests to <paramref name="host"/>, waiting until at least <paramref name="requests"/> requests were logged.</summary>
    public async Task<IReadOnlyList<ProxyEvent>> EventsAsync(string host, int requests)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (true)
        {
            var events = _events.Where(e => e.Url.Host == host).ToList();
            if (events.Count(e => e.Type == "request") >= requests || DateTimeOffset.UtcNow > deadline)
            {
                return events;
            }

            await Task.Delay(50);
        }
    }

    private void OnLine(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        _output.Enqueue(line);
        try
        {
            using var json = JsonDocument.Parse(line);
            var root = json.RootElement;
            var type = root.GetProperty("type").GetString();
            if (type == "result" && root.GetProperty("data").TryGetProperty("apiUrl", out var api))
            {
                _api = api.GetString();
            }
            else if (type == "log" && root.GetProperty("message").GetString()!.Contains($"listening on 127.0.0.1:{Port}", StringComparison.Ordinal))
            {
                _listening.TrySetResult();
            }
            else if (root.TryGetProperty("url", out var url) && type is not null)
            {
                _events.Enqueue(new ProxyEvent(
                    type,
                    root.GetProperty("message").GetString() ?? "",
                    root.TryGetProperty("plugin", out var plugin) ? plugin.GetString() : null,
                    new Uri(url.GetString()!),
                    root.GetProperty("timestamp").GetDateTimeOffset()));
            }
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            // A line that is not a JSON Lines event (for example a banner): kept in _output only.
        }
    }
}

/// <summary>One event of Dev Proxy's JSON Lines output: <c>request</c> when a request arrives, <c>mock</c> when a mock answers it, <c>error</c> when a chaos plugin fails it...</summary>
public sealed record ProxyEvent(string Type, string Message, string? Plugin, Uri Url, DateTimeOffset Timestamp);

/// <summary>Records every request the chat client sends: when, its body, and the answer's status and <c>Retry-After</c>.</summary>
/// <param name="together">
/// The first <paramref name="together"/> requests wait for one another, then go out at once (0: none waits). A rate limit of a few calls per
/// window then sees them in the same window, however slowly a loaded machine starts the jobs that send them.
/// </param>
public sealed class Wire(int together = 0) : DelegatingHandler
{
    private readonly ConcurrentQueue<WireCall> _calls = new();
    private readonly TaskCompletionSource _gathered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _arrived;

    /// <summary>The calls, in order.</summary>
    public IReadOnlyList<WireCall> Calls => [.. _calls];

    /// <summary>The request bodies, in order.</summary>
    public IReadOnlyList<string> Bodies => [.. _calls.Select(c => c.Body)];

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        var arrived = Interlocked.Increment(ref _arrived);
        if (arrived <= together)
        {
            if (arrived == together)
            {
                _gathered.SetResult();
            }

            await _gathered.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
        }

        var sentAt = DateTimeOffset.UtcNow;
        var response = await base.SendAsync(request, cancellationToken);
        _calls.Enqueue(new WireCall(sentAt, DateTimeOffset.UtcNow, body, (int)response.StatusCode, response.Headers.RetryAfter?.Delta));
        return response;
    }
}

/// <summary>One call recorded by <see cref="Wire"/>.</summary>
public sealed record WireCall(DateTimeOffset SentAt, DateTimeOffset AnsweredAt, string Body, int Status, TimeSpan? RetryAfter);
