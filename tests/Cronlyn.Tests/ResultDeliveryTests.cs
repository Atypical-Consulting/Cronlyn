using System.Net.Http.Headers;
using Cronlyn.Engine;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Tests;

/// <summary>docs/integrations.md "What the target answers": a Retry-After header, in seconds or as a date, sets the next attempt.</summary>
public class ResultDeliveryTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_retry_after_date_is_the_next_attempt()
        => ResultDelivery.RetryAt(new RetryConditionHeaderValue(Now.AddMinutes(5)), Now).ShouldBe(Now.AddMinutes(5));

    [Fact]
    public void A_retry_after_delay_is_added_to_now()
        => ResultDelivery.RetryAt(new RetryConditionHeaderValue(TimeSpan.FromSeconds(120)), Now).ShouldBe(Now.AddSeconds(120));

    [Fact]
    public void No_retry_after_leaves_the_retry_policy_s_delay() => ResultDelivery.RetryAt(null, Now).ShouldBeNull();

    [Fact]
    public void A_node_resolves_an_http_client_factory_without_add_http_client()
        => new ServiceCollection().AddCronlyn(c => c.UseInMemory()).BuildServiceProvider().GetService<IHttpClientFactory>().ShouldNotBeNull();
}
