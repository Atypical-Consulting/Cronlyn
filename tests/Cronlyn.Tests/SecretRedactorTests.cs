using System.Text.RegularExpressions;

namespace Cronlyn.Tests;

/// <summary>docs/mcp.md "Secret redaction": secrets never leave Cronlyn in logs sent to an LLM or an agent.</summary>
public partial class SecretRedactorTests
{
    private static readonly SecretRedactor Redactor = new([]);

    /// <summary>Each line carries the password "Xy7!pq(9)" in one of the forms secrets travel in; the first four leaked before the fix.</summary>
    [Theory]
    [InlineData("postgres://app:Xy7!pq(9)@db.internal:5432/orders", "postgres://app:[REDACTED]@db.internal:5432/orders")]
    [InlineData("redis://default:Xy7!pq(9)@cache:6379/0", "redis://default:[REDACTED]@cache:6379/0")]
    [InlineData("{\"password\":\"Xy7!pq(9)\",\"user\":\"app\"}", "{\"password\":\"[REDACTED]\",\"user\":\"app\"}")]
    [InlineData("Data Source=x;Pwd=\"Xy7!pq(9) a;b\";Pooling=false", "Data Source=x;Pwd=\"[REDACTED]\";Pooling=false")]
    [InlineData("Data Source=x;Password='Xy7!pq(9)'", "Data Source=x;Password='[REDACTED]'")]
    [InlineData("Host=db;Username=app;Password=Xy7!pq(9);Database=orders", "Host=db;Username=app;Password=[REDACTED];Database=orders")]
    [InlineData("Server=tcp:sql,1433;User Id=sa;pwd = Xy7!pq(9); Encrypt=True", "Server=tcp:sql,1433;User Id=sa;pwd = [REDACTED]; Encrypt=True")]
    [InlineData("https://api.example.com/v1/items?api_key=Xy7!pq(9)&page=2", "https://api.example.com/v1/items?api_key=[REDACTED]&page=2")]
    [InlineData("config client-secret: Xy7!pq(9) loaded", "config client-secret: [REDACTED] loaded")]
    [InlineData("retrying with accessToken=Xy7!pq(9)\nnext line", "retrying with accessToken=[REDACTED]\nnext line")]
    [InlineData("Authorization: Bearer abc.DEF-123_~+/==", "Authorization: Bearer [REDACTED]")]
    [InlineData("calling with sk-proj-abcdefghijklmnop1234 now", "calling with [REDACTED] now")]
    [InlineData("key AKIAABCDEFGHIJKLMNOP.", "key [REDACTED].")]
    public void Secrets_are_redacted_and_the_rest_of_the_line_is_kept(string line, string redacted)
    {
        Redactor.Redact(line).ShouldBe(redacted);
        Redactor.Redact(redacted).ShouldBe(redacted);
    }

    [Theory]
    [InlineData("Host=db;Port=5432;Database=orders")]
    [InlineData("https://example.com/a?b=c&d=e")]
    [InlineData("ftp://example.com/file")]
    [InlineData("tokenizer ready, passwordless login, secretary=Ann")]
    [InlineData("sk-short AKIA Bearer")]
    [InlineData("")]
    public void Text_without_a_secret_is_left_unchanged(string text) => Redactor.Redact(text).ShouldBe(text);

    [Fact]
    public void Extra_patterns_from_the_builder_are_applied_after_the_built_in_ones()
    {
        var redactor = new SecretRedactor([Iban(), CardPair()]);
        (redactor.Redact("pay iban=BE71096123456769 card 1234-5678 pwd=hunter22")).ShouldBe("pay [REDACTED] card [REDACTED] pwd=[REDACTED]");
        redactor.ExtraPatterns.Count.ShouldBe(2);
        Should.Throw<ArgumentNullException>(() => redactor.Redact(null!));
    }

    [GeneratedRegex(@"iban=\w+")]
    private static partial Regex Iban();

    [GeneratedRegex(@"\b\d{4}-\d{4}\b")]
    private static partial Regex CardPair();
}
