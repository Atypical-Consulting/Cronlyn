using System.Buffers.Text;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Cronlyn.Mcp;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Cronlyn.Mcp
{
    /// <summary>
    /// API keys for agents and automation on the MCP endpoint, configured with <c>s.AddApiKeys(section)</c>. Each key has a name, the SHA-256
    /// of the key and permissions; the key itself is never stored, logged or audited. A client sends it as <c>Authorization: Bearer &lt;key&gt;</c>
    /// or <c>X-Api-Key: &lt;key&gt;</c>, and the audit log records <c>api-key:&lt;name&gt;</c>.
    /// </summary>
    public static class CronlynApiKeys
    {
        /// <summary>The authentication scheme of API keys.</summary>
        public const string Scheme = "CronlynApiKey";

        /// <summary>The header a client can send the key in, instead of <c>Authorization: Bearer</c>.</summary>
        public const string Header = "X-Api-Key";

        /// <summary>A new random key: 32 bytes from a cryptographic generator, base64url, prefixed with <c>crn_</c>. Give it to the client once.</summary>
        public static string NewKey() => "crn_" + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

        /// <summary>The value to configure for <paramref name="key"/>: its SHA-256, as 64 lowercase hex digits.</summary>
        public static string Hash(string key) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    }

    /// <summary>Marks the endpoints of <c>MapCronlynMcp</c>: the only ones where an API key authenticates.</summary>
    internal sealed class McpEndpointMetadata;

    internal sealed record ApiKey(string Name, byte[] Hash, CronlynPermissions Permissions);

    /// <summary>The configured keys, parsed at startup (invalid configuration throws) and again whenever the configuration reloads.</summary>
    internal sealed class ApiKeyStore
    {
        private ApiKey[] _keys;

        public ApiKeyStore(IConfiguration configuration)
        {
            _keys = Parse(configuration);
            ChangeToken.OnChange(configuration.GetReloadToken, () =>
            {
                try
                {
                    _keys = Parse(configuration);
                }
                catch (InvalidOperationException)
                {
                    // An invalid reload accepts no key at all rather than keeping keys an operator meant to change.
                    _keys = [];
                }
            });
        }

        /// <summary>The key whose hash matches, comparing every configured hash in constant time.</summary>
        public ApiKey? Find(string presented)
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(presented));
            ApiKey? found = null;
            foreach (var key in _keys)
            {
                if (CryptographicOperations.FixedTimeEquals(hash, key.Hash))
                {
                    found ??= key;
                }
            }

            return found;
        }

        /// <summary><c>&lt;name&gt;:Hash</c> (64 hex digits) and <c>&lt;name&gt;:Permissions</c> (an array, or one comma- or space-separated string).</summary>
        internal static ApiKey[] Parse(IConfiguration configuration) => [.. configuration.GetChildren().Select(entry =>
        {
            // The messages name the key, never its hash.
            var hash = entry["Hash"] ?? "";
            if (hash.Length != 64 || !hash.All(char.IsAsciiHexDigit))
            {
                throw new InvalidOperationException($"The API key '{entry.Key}' needs a Hash: the SHA-256 of the key, 64 hex digits (CronlynApiKeys.Hash).");
            }

            var section = entry.GetSection("Permissions");
            var names = section.GetChildren().Select(c => c.Value ?? "").Append(section.Value ?? "")
                .SelectMany(v => v.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries));
            var permissions = CronlynPermissions.None;
            foreach (var name in names)
            {
                permissions |= CronlynAuthorization.Parse(name)
                    ?? throw new InvalidOperationException($"The API key '{entry.Key}' has an unknown permission '{name}'. Use jobs:read, jobs:write, jobs:delete, approvals:decide or audit:read.");
            }

            return new ApiKey(entry.Key, Convert.FromHexString(hash), permissions);
        })];
    }

    /// <summary>
    /// Authenticates <c>X-Api-Key</c>, or <c>Authorization: Bearer</c> when the token is a configured key (another bearer token is left to the
    /// app's own scheme). Failures carry one generic message, whatever was wrong, and nothing of the key.
    /// </summary>
    internal sealed class ApiKeyHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, ApiKeyStore keys)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        internal const string PermissionClaim = "cronlyn_permission";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            // Only the MCP endpoint accepts keys. When this scheme is the app's only one, ASP.NET Core makes it the default scheme:
            // the dashboard and the app's own endpoints must still not take a key for a signed-in user.
            if (Context.GetEndpoint()?.Metadata.GetMetadata<McpEndpointMetadata>() is null)
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var header = Request.Headers[CronlynApiKeys.Header].ToString();
            var bearer = header.Length == 0 && Request.Headers.Authorization.ToString() is var authorization
                && authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? authorization[7..].Trim() : null;
            var presented = header.Length > 0 ? header : bearer;
            if (string.IsNullOrEmpty(presented))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            if (keys.Find(presented) is not { } key)
            {
                return Task.FromResult(bearer is null ? AuthenticateResult.Fail("Invalid API key.") : AuthenticateResult.NoResult());
            }

            Claim[] claims =
            [
                new(ClaimTypes.Name, "api-key:" + key.Name),
                .. Enum.GetValues<CronlynPermissions>().Where(p => p is not (CronlynPermissions.None or CronlynPermissions.All) && key.Permissions.HasFlag(p))
                    .Select(p => new Claim(PermissionClaim, p.ToString())),
            ];
            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, CronlynApiKeys.Scheme));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, CronlynApiKeys.Scheme)));
        }
    }
}

namespace Cronlyn
{
    /// <summary>API keys for the MCP endpoint (<c>s.AddApiKeys(...)</c>).</summary>
    public static class CronlynApiKeyExtensions
    {
        /// <summary>
        /// Accepts the API keys of <paramref name="configuration"/> on the MCP endpoint, each with its own permissions, next to the app's own
        /// authentication. Several keys can be active at once, to rotate them. The section is read again when the configuration reloads.
        /// </summary>
        /// <example><c>s.AddApiKeys(builder.Configuration.GetSection("Cronlyn:ApiKeys"))</c> with
        /// <c>{ "ci-pipeline": { "Hash": "&lt;sha-256 hex&gt;", "Permissions": [ "jobs:read", "jobs:write" ] } }</c>.</example>
        public static CronlynSecurityBuilder AddApiKeys(this CronlynSecurityBuilder security, IConfiguration configuration)
        {
            ArgumentNullException.ThrowIfNull(configuration);
            security.Services.AddSingleton(new ApiKeyStore(configuration));
            security.Services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, ApiKeyHandler>(CronlynApiKeys.Scheme, null);
            security.Authorization.RemoteSchemes.Add(CronlynApiKeys.Scheme);

            // A second scheme must not take the app's single scheme away as its default.
            security.Services.PostConfigure<AuthenticationOptions>(options =>
            {
                var others = options.Schemes.Where(s => s.Name != CronlynApiKeys.Scheme).ToList();
                if (options.DefaultScheme is null && options.DefaultAuthenticateScheme is null && others.Count == 1)
                {
                    options.DefaultScheme = others[0].Name;
                }
            });

            // Only identities this handler issued carry permissions this way.
            return security.Grant(user => user.Identities
                .Where(i => i.IsAuthenticated && i.AuthenticationType == CronlynApiKeys.Scheme)
                .SelectMany(i => i.FindAll(ApiKeyHandler.PermissionClaim))
                .Aggregate(CronlynPermissions.None, (permissions, claim) => permissions | Enum.Parse<CronlynPermissions>(claim.Value)));
        }
    }
}
