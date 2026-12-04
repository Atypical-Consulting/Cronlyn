using System.Text.Json;
using Microsoft.Playwright;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Cronlyn.E2E;

/// <summary>The installed Google Chrome, driven by Playwright (<c>Channel = "chrome"</c>: no browser download).</summary>
public sealed class Chrome : IAsyncLifetime
{
    private IPlaywright? _playwright;

    public IBrowser? Browser { get; private set; }

    /// <summary>Why the browser could not start, when it could not.</summary>
    public string? Unavailable { get; private set; }

    public async ValueTask InitializeAsync()
    {
        try
        {
            _playwright = await Playwright.CreateAsync();
            Browser = await _playwright.Chromium.LaunchAsync(new() { Channel = "chrome", Headless = true });
        }
        catch (PlaywrightException e)
        {
            Unavailable = e.Message;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Browser is not null)
        {
            await Browser.DisposeAsync();
        }

        _playwright?.Dispose();
    }
}

/// <summary>Small helpers shared by the tests.</summary>
internal static class TestHelpers
{
    public static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    /// <summary>Polls <paramref name="condition"/> until it holds; fails with <paramref name="what"/> after <paramref name="timeout"/>.</summary>
    public static async Task EventuallyAsync(Func<Task<bool>> condition, string what, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new ShouldAssertException($"Timed out waiting for: {what}");
            }

            await Task.Delay(200, Cancellation);
        }
    }

    public static async Task<CallToolResult> CallAsync(this McpClient client, string tool, Dictionary<string, object?> arguments)
        => await client.CallToolAsync(tool, arguments, cancellationToken: Cancellation);

    public static JsonElement Structured(this CallToolResult result)
        => result.StructuredContent ?? throw new InvalidOperationException("No structured content: " + Text(result));

    public static string Text(this CallToolResult result) => string.Join("\n", result.Content.OfType<TextContentBlock>().Select(t => t.Text));

    /// <summary>Enqueues an exposed job now through <c>schedule_job</c>, as <c>otto</c>, and returns its id.</summary>
    public static async Task<string> EnqueueAsync(this WorkerApp app, string jobName)
    {
        await using var client = await app.McpAsync("otto");
        var result = await client.CallAsync("schedule_job", new() { ["jobName"] = jobName });
        result.IsError.ShouldNotBe(true, result.Text());
        return result.Structured().GetProperty("jobId").GetString()!;
    }

    public static async Task<string> JobStateAsync(this WorkerApp app, string jobId)
    {
        await using var client = await app.McpAsync("rita");
        var result = await client.CallAsync("get_job", new() { ["jobId"] = jobId });
        result.IsError.ShouldNotBe(true, result.Text());
        return result.Structured().GetProperty("state").GetString()!;
    }

    /// <summary>Enqueues <c>always-fails</c> and waits until it is dead-lettered (its retry policy has a single attempt).</summary>
    public static async Task<string> DeadLetteredJobAsync(this WorkerApp app)
    {
        var id = await app.EnqueueAsync("always-fails");
        await EventuallyAsync(async () => await app.JobStateAsync(id) == "DeadLettered", $"job {id} to be dead-lettered");
        return id;
    }
}
