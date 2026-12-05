namespace Cronlyn.Remote;

/// <summary>Marks the endpoints of <c>MapCronlynMcp</c> and <c>MapCronlynApi</c>: the only ones where a Cronlyn API key authenticates.</summary>
internal sealed class RemoteEndpointMetadata;

/// <summary>Registered by <c>UseApi</c>: this application sends its jobs to another Cronlyn API, over HTTP, with this client unless the options give one.</summary>
internal sealed class RemoteApiClient : IDisposable
{
    /// <summary>The client of <c>UseApi</c> when its options give none.</summary>
    public HttpClient Http { get; } = new();

    public void Dispose() => Http.Dispose();
}
