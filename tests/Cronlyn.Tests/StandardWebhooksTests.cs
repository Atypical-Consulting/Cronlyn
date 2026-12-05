using Cronlyn.Engine;

namespace Cronlyn.Tests;

/// <summary>docs/integrations.md "Sign the request": the Standard Webhooks signature of a result delivery.</summary>
public class StandardWebhooksTests
{
    // The test vector of the reference C# library, verifyWebhookSignWorks:
    // https://github.com/standard-webhooks/standard-webhooks/blob/main/libraries/csharp/StandardWebhooks.Tests/WebhookTest.cs
    private const string Id = "msg_p5jXN8AQM9LWM0D4loKWxJek";
    private const string Body = "{\"test\": 2432232314}";
    private const string Expected = "v1,g0hM9SsE+OTPJTGt/tmIKtSyZlE3uFJELVlNIOLJ1OE=";
    private static readonly DateTimeOffset Timestamp = DateTimeOffset.FromUnixTimeSeconds(1614265330);

    [Fact]
    public void A_whsec_secret_signs_the_published_test_vector()
        => StandardWebhooks.Sign("whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw", Id, Timestamp, Body).ShouldBe(Expected);

    [Fact]
    public void A_secret_without_the_whsec_prefix_signs_the_same()
        => StandardWebhooks.Sign("MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw", Id, Timestamp, Body).ShouldBe(Expected);

    [Theory]
    [InlineData("whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw", true)]
    [InlineData("MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw", true)]
    [InlineData("whsec_", false)]
    [InlineData("whsec_not base64!", false)]
    public void Only_a_non_empty_base64_key_is_a_valid_secret(string secret, bool valid) => StandardWebhooks.IsValidSecret(secret).ShouldBe(valid);
}
