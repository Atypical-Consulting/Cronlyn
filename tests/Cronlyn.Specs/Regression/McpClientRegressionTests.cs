using Cronlyn.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Time.Testing;
using ModelContextProtocol.Client;

namespace Cronlyn.Specs.Regression;

/// <summary>
/// The MCP client the scenarios connect. Its first request, <c>server/discover</c>, had the SDK's 5-second probe timeout: on a loaded run the
/// host's first answer came later, once its headers were sent, so the client dropped the response and failed with "POST response completed
/// without a reply to request with ID: 1".
/// </summary>
public sealed class McpClientRegressionTests
{
    [Fact]
    public async Task The_scenarios_MCP_client_connects_however_long_the_first_answer_takes()
    {
        var key = CronlynApiKeys.NewKey();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = 0;
        await using var app = await SecurityRegressionTests.WebAppAsync(SecurityRegressionTests.ApiKeys(("agent", key, "jobs:read")), security: null, middleware: a => a.Use(async (context, next) =>
        {
            if (context.Request.Method == "POST" && Interlocked.Exchange(ref first, 1) == 0)
            {
                context.Response.Body = new HeldStream(context.Response.Body, held, release.Task);
            }

            await next();
        }));
        var clock = new FakeTimeProvider();
        var options = CronlynTestContext.McpClientOptions;
        options.TimeProvider = clock; // the client's probe and connect timeouts run on this clock

        var http = app.GetTestClient();
        http.DefaultRequestHeaders.Add(CronlynApiKeys.Header, key);
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(http.BaseAddress!, "/cronlyn/mcp"), TransportMode = HttpTransportMode.StreamableHttp },
            http,
            ownsHttpClient: true);
        var connecting = McpClient.CreateAsync(transport, options, cancellationToken: Xunit.TestContext.Current.CancellationToken);

        await held.Task; // the first answer has its headers sent and waits
        clock.Advance(TimeSpan.FromSeconds(6)); // past the SDK's default 5-second discover probe
        release.SetResult();

        await using var client = await connecting;
        client.ServerCapabilities.Tools.ShouldNotBeNull();
    }

    /// <summary>A response body whose first write (the first answer, after the headers were flushed) waits for <c>release</c>.</summary>
    private sealed class HeldStream(Stream inner, TaskCompletionSource held, Task release) : Stream
    {
        private int _writes;

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush() => inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Length > 0 && Interlocked.Increment(ref _writes) == 1)
            {
                held.SetResult();
                await release;
            }

            await inner.WriteAsync(buffer, cancellationToken);
        }
    }
}
