using System.Net;

namespace Cronlyn.Demo;

/// <summary>
/// Which visitors get the demo's DEV-ONLY shortcuts (<c>DemoAuth</c>): the local machine, or anyone when
/// <c>Demo:TrustNonLocalVisitors</c> is on. Docker port publishing and Codespaces forwarding make every request non-local, so the
/// container image and the dev container turn it on. Never on a host others can reach. No dependency on the rest of the demo:
/// tests/Cronlyn.Tests compiles this file too.
/// </summary>
public static class DemoVisitors
{
    public const string TrustNonLocalVisitorsKey = "Demo:TrustNonLocalVisitors";

    public static bool IsTrusted(IPAddress? remote, bool trustNonLocalVisitors)
        => trustNonLocalVisitors || remote is null || IPAddress.IsLoopback(remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote);
}
