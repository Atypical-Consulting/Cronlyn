namespace Cronlyn;

/// <summary>How a client-mode application calls another application's Cronlyn HTTP API (<c>cronlyn.UseApi(address, api => ...)</c>).</summary>
public sealed class CronlynApiClientOptions
{
    /// <summary>The API key sent as <c>X-Api-Key</c> with every request; null to send none (an <see cref="HttpClient"/> that authenticates).</summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// The <see cref="System.Net.Http.HttpClient"/> to send the requests with, for a bearer token, service discovery or your own handlers,
    /// typically from <c>IHttpClientFactory</c>; null for a client of Cronlyn's own.
    /// </summary>
    public Func<IServiceProvider, HttpClient>? HttpClient { get; set; }
}
