using System.Text.RegularExpressions;

namespace Cronlyn.Properties;

/// <summary>docs/mcp.md "Secret redaction": secrets never leave Cronlyn in logs sent to an LLM or an agent.</summary>
public partial class SecretRedactorProperties
{
    private static readonly SecretRedactor Redactor = new([]);

    /// <summary>A generated password: letters, digits and the symbols passwords use, at least 8 characters.</summary>
    private static readonly Gen<string> Passwords = Gen.String[Gen.Char["abcdefghijkmnopqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789!$()*+-.<>[]^_{|}~"], 8, 32]
        .Where(p => p.Any(char.IsLetter) && p.Any(char.IsDigit));

    private static readonly Gen<string> Keys = Gen.OneOf(
        "Password", "password", "PASSWORD", "Pwd", "pwd", "passwd", "secret", "client_secret", "client-secret", "clientsecret",
        "api_key", "api-key", "apikey", "ApiKey", "access_key", "access-token", "accessToken", "token", "auth_token", "authToken");

    /// <summary>A log line that carries the password in one of the forms secrets travel in.</summary>
    private static readonly Gen<(string Line, string Password)> LinesWithSecret = Gen.Select(Passwords, Keys, Gen.Int[0, 11], (password, key, form) => (form switch
    {
        0 => $"Host=db.internal;Port=5432;Username=app;{key}={password};Database=orders",
        1 => $"Server=tcp:sql,1433;User Id=sa;{key} = {password}; Encrypt=True",
        2 => $"connection failed: {key}={password}",
        3 => $"https://api.example.com/v1/items?{key}={password}&page=2",
        4 => $"config {key}: {password} loaded",
        5 => $"Data Source=x;{key}=\"{password}\";Pooling=false",
        6 => $"Data Source=x;{key}='{password}'",
        7 => $"Authorization: Bearer {password = new string([.. password.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~' or '+')])}",
        8 => $"postgres://app:{password}@db.internal:5432/orders",
        9 => $"redis://default:{password}@cache:6379/0",
        10 => $"{{\"{key}\":\"{password}\",\"user\":\"app\"}}",
        _ => $"retrying with {key}={password}\nnext line",
    }, password));

    /// <summary>Text without a secret: identifiers, numbers, key=value pairs that are not secrets, URLs without credentials.</summary>
    private static readonly Gen<string> CleanText = Gen.OneOf(
            Gen.OneOf("Host=db;Port=5432;Database=orders", "timeout after 30s", "SqlException: deadlock victim", "user=app", "https://example.com/a?b=c&d=e",
                "job 'sync-invoices' failed 3 of 5 attempts", "tokenizer ready", "passwordless login", "secretary=Ann", "sk-short", "Bearer", "key: value",
                "2026-12-04T10:00:00Z [Error] boom", "ftp://example.com/file", "mailto:ops@example.com", "id=42, state=Failed", "{\"name\":\"x\"}", "  ", "",
                "Password", "password reset requested", "AKIA", "émoji ✓ ünïcode"),
            Gen.String[Gen.Char["abcdefghijklmnopqrstuvwxyz0123456789 .,;:=&/_-()[]{}\"'\n"], 0, 60])
        .Array[1, 4].Select(parts => string.Join(" ", parts))
        .Where(text => !SecretLike().IsMatch(text));

    [Fact]
    public void A_generated_password_never_survives_redaction() =>
        LinesWithSecret.Sample((line, password) =>
        {
            var redacted = Redactor.Redact(line);
            redacted.ShouldNotContain(password);
            redacted.ShouldContain(SecretRedactor.Replacement);
        });

    [Fact]
    public void Text_without_a_secret_is_left_unchanged() =>
        CleanText.Sample(text => Redactor.Redact(text).ShouldBe(text));

    [Fact]
    public void Redaction_keeps_the_rest_of_the_line_and_is_idempotent() =>
        Gen.Select(Passwords, Keys).Sample((password, key) =>
        {
            var line = $"Host=db;Username=app;{key}={password};Database=orders";
            var redacted = Redactor.Redact(line);
            redacted.ShouldBe($"Host=db;Username=app;{key}={SecretRedactor.Replacement};Database=orders");
            Redactor.Redact(redacted).ShouldBe(redacted);
        });

    [Fact]
    public void Quotes_around_a_value_are_kept_and_everything_inside_them_is_redacted() =>
        Gen.Select(Passwords, Gen.OneOf('"', '\'')).Sample((password, quote) =>
            (Redactor.Redact($"Pwd={quote}{password} {password}{quote};Host=x")).ShouldBe($"Pwd={quote}{SecretRedactor.Replacement}{quote};Host=x"));

    [Fact]
    public void Provider_keys_and_bearer_tokens_are_redacted_wherever_they_appear() =>
        Gen.Select(Gen.String[Gen.Char.AlphaNumeric, 16, 40], Gen.OneOf("sk-", "pk-", "rk-", "sk-proj-")).Sample((body, prefix) =>
        {
            (Redactor.Redact($"calling with {prefix}{body} now")).ShouldBe($"calling with {SecretRedactor.Replacement} now");
            (Redactor.Redact($"Authorization: bearer {body}==").Replace("bearer", "Bearer", StringComparison.Ordinal)).ShouldBe($"Authorization: Bearer {SecretRedactor.Replacement}");
        });

    [Fact]
    public void Aws_access_key_ids_are_redacted() =>
        Gen.String[Gen.Char["ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789"], 16, 16].Sample(id =>
            (Redactor.Redact($"key AKIA{id}.")).ShouldBe($"key {SecretRedactor.Replacement}."));

    [GeneratedRegex(@"(?i)\b(password|pwd|passwd|secret|token|api[_-]?key|apikey|access[_-]?key|client[_-]?secret|auth[_-]?token|access[_-]?token|bearer)\b|\b(sk|pk|rk)-\w{16}|AKIA[0-9A-Z]{16}|://[^/\s@]*:[^@\s]*@")]
    private static partial Regex SecretLike();
}
