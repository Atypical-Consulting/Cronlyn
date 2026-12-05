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

    [Fact]
    public void A_retry_after_further_than_one_hour_is_capped_at_one_hour()
        => ResultDelivery.RetryAt(new RetryConditionHeaderValue(TimeSpan.FromHours(2)), Now).ShouldBe(Now.AddHours(1));

    [Fact]
    public void The_delivery_job_of_a_job_is_named_after_it() => ResultDelivery.JobName("orders").ShouldBe("orders:send");

    [Theory]
    [InlineData("https://example.com/hook", true)]
    [InlineData("http://localhost:5000/hook", true)]
    [InlineData("http://127.0.0.1/hook", true)]
    [InlineData("http://example.com/hook", false)]
    [InlineData("ftp://localhost/hook", false)]
    public void Only_https_or_a_loopback_http_address_is_a_target(string uri, bool allowed)
        => HttpTargets.IsHttpsOrLoopback(new Uri(uri)).ShouldBe(allowed);

    public static TheoryData<string, Action<CronlynBuilder>, string> Refusals => new()
    {
        { "no result", c => c.AddHourlyJob(job => job.SendResultTo("orders", "api/orders")), "The job 'hourly' returns no result to send." },
        {
            "leading slash",
            c => c.AddVersionedJob(job => job.SendResultTo("orders", "/api/orders")),
            "The job 'versioned' sends its result to the path '/api/orders', which is not relative to the client's base address."
        },
        {
            "absolute",
            c => c.AddVersionedJob(job => job.SendResultTo("orders", "https://evil.example/api")),
            "The job 'versioned' sends its result to the path 'https://evil.example/api', which is not relative to the client's base address."
        },
        { "secret", c => c.AddVersionedJob(job => job.SendResultTo("orders", "api/orders", "whsec_not base64!")), "The signing secret of the job 'versioned' is not a Standard Webhooks secret." },
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task A_delivery_that_cannot_work_fails_the_start(string reason, Action<CronlynBuilder> configure, string message)
    {
        var refusal = await Should.ThrowAsync<CronlynException>(() => TestHost.StartAsync(configure), reason);

        (refusal.Code, refusal.Message).ShouldBe((CronlynErrorCodes.InvalidRequest, message));
    }
}
