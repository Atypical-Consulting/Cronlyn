using System.Net;
using Cronlyn.Demo;

namespace Cronlyn.Tests;

/// <summary>
/// samples/Cronlyn.Demo/README.md "Run it in a container": the demo's DEV-ONLY shortcuts (local operator, demo token, approver sign-in)
/// go to the local machine only, unless <c>Demo:TrustNonLocalVisitors</c> is on, as the container image sets it.
/// </summary>
public class DemoVisitorsTests
{
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("::ffff:127.0.0.1")]
    public void The_local_machine_is_trusted_with_the_switch_off_or_on(string address)
    {
        DemoVisitors.IsTrusted(IPAddress.Parse(address), trustNonLocalVisitors: false).ShouldBeTrue();
        DemoVisitors.IsTrusted(IPAddress.Parse(address), trustNonLocalVisitors: true).ShouldBeTrue();
    }

    /// <summary>172.17.0.1 is what the app sees behind Docker's port publishing: the bridge gateway, not loopback.</summary>
    [Theory]
    [InlineData("172.17.0.1")]
    [InlineData("::ffff:192.168.1.20")]
    [InlineData("2001:db8::1")]
    public void Another_address_is_trusted_only_with_the_switch_on(string address)
    {
        DemoVisitors.IsTrusted(IPAddress.Parse(address), trustNonLocalVisitors: false).ShouldBeFalse();
        DemoVisitors.IsTrusted(IPAddress.Parse(address), trustNonLocalVisitors: true).ShouldBeTrue();
    }
}
