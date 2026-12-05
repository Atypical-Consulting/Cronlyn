using System.Text;
using Cronlyn.Engine;

namespace Cronlyn.Tests;

/// <summary>docs/integrations.md "Verify the sender": the verdicts of the HMAC and Standard Webhooks verifiers for known bytes.</summary>
public class WebhookVerifierTests
{
    // GitHub's documented example: https://docs.github.com/en/webhooks/using-webhooks/validating-webhook-deliveries#testing-the-webhook-payload-validation
    private const string GitHubSecret = "It's a Secret to Everybody";
    private const string GitHubBody = "Hello, World!";
    private const string GitHubSignature = "sha256=757107ea0eb2509fc211221cce984b8a37570b6d7586c22c46f4379c8b043e17";

    // The test vector of the Standard Webhooks reference C# library (see StandardWebhooksTests).
    private const string Secret = "whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw";
    private const string Id = "msg_p5jXN8AQM9LWM0D4loKWxJek";
    private const string Body = "{\"test\": 2432232314}";
    private const string Signature = "v1,g0hM9SsE+OTPJTGt/tmIKtSyZlE3uFJELVlNIOLJ1OE=";
    private static readonly DateTimeOffset Timestamp = DateTimeOffset.FromUnixTimeSeconds(1614265330);

    [Theory]
    [InlineData(GitHubSignature, true)]
    [InlineData("sha256=757107EA0EB2509FC211221CCE984B8A37570B6D7586C22C46F4379C8B043E17", true)]
    [InlineData("757107ea0eb2509fc211221cce984b8a37570b6d7586c22c46f4379c8b043e17", false)] // no prefix
    [InlineData("sha256=857107ea0eb2509fc211221cce984b8a37570b6d7586c22c46f4379c8b043e17", false)]
    [InlineData("sha256=757107ea", false)]
    [InlineData("sha256=not hex", false)]
    public void Hmac_hex_accepts_only_GitHubs_documented_signature(string header, bool accepted)
        => (WebhookTrigger.VerifyHmac(Encoding.UTF8.GetBytes(GitHubSecret), "X-Hub-Signature-256", HmacEncoding.Hex, "sha256=", Request(GitHubBody, ("X-Hub-Signature-256", header))) is null)
            .ShouldBe(accepted);

    [Fact]
    public void Hmac_base64_accepts_the_same_signature_in_base64()
        => WebhookTrigger.VerifyHmac(
            Encoding.UTF8.GetBytes(GitHubSecret), "X-Shopify-Hmac-Sha256", HmacEncoding.Base64, null,
            Request(GitHubBody, ("X-Shopify-Hmac-Sha256", Convert.ToBase64String(Convert.FromHexString(GitHubSignature["sha256=".Length..]))))).ShouldBeNull();

    [Fact]
    public void Hmac_without_its_header_says_which_is_missing()
        => WebhookTrigger.VerifyHmac(Encoding.UTF8.GetBytes(GitHubSecret), "X-Hub-Signature-256", HmacEncoding.Hex, "sha256=", Request(GitHubBody))
            .ShouldBe("the header 'X-Hub-Signature-256' is missing.");

    [Fact]
    public void Standard_webhooks_accepts_the_published_test_vector()
        => StandardWebhooks.Verify(Secret, Standard(Signature), Timestamp).ShouldBeNull();

    [Fact]
    public void Standard_webhooks_accepts_any_signature_of_a_rotation_list()
        => StandardWebhooks.Verify(Secret, Standard($"v1,bm90LXRoZS1zaWduYXR1cmU= {Signature}"), Timestamp).ShouldBeNull();

    [Fact]
    public void Standard_webhooks_refuses_a_changed_body()
        => StandardWebhooks.Verify(Secret, Standard(Signature, body: "{\"test\": 1}"), Timestamp).ShouldBe("no v1 signature in 'webhook-signature' matches the body.");

    [Theory]
    [InlineData(300, true)]
    [InlineData(301, false)]
    [InlineData(-300, true)]
    [InlineData(-301, false)]
    public void Standard_webhooks_accepts_a_timestamp_up_to_5_minutes_away(int seconds, bool accepted)
        => (StandardWebhooks.Verify(Secret, Standard(Signature), Timestamp.AddSeconds(seconds)) is null).ShouldBe(accepted);

    [Fact]
    public void Standard_webhooks_refuses_a_request_without_its_headers()
        => StandardWebhooks.Verify(Secret, Request(Body), Timestamp).ShouldBe("the headers webhook-id, webhook-timestamp (Unix seconds) and webhook-signature are required.");

    private static WebhookRequest Standard(string signature, string body = Body) => Request(
        body, ("webhook-id", Id), ("webhook-timestamp", StandardWebhooks.UnixSeconds(Timestamp)), ("webhook-signature", signature));

    private static WebhookRequest Request(string body, params (string Name, string Value)[] headers)
    {
        var map = headers.ToDictionary(h => h.Name, h => h.Value, StringComparer.OrdinalIgnoreCase);
        return new WebhookRequest(Encoding.UTF8.GetBytes(body), h => map.GetValueOrDefault(h), _ => null);
    }
}
