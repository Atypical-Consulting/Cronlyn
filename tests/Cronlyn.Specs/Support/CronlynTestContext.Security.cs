using System.Security.Claims;
using Cronlyn.Specs.Steps.Core;
using Microsoft.Extensions.Configuration;

namespace Cronlyn.Specs.Support;

// Owned by the AUTH work package (Security.feature).
public sealed partial class CronlynTestContext
{
    private readonly List<Action<CronlynSecurityBuilder>> _security = [];

    /// <summary>
    /// The scenario's <c>cronlyn.Security(...)</c>, applied to the nodes, the MCP host and the dashboard's TestServer app. Without any,
    /// the apps keep the defaults (the MCP host still maps the agent's <c>permission</c> claims unless <see cref="McpDefaultPermissions"/>).
    /// </summary>
    public void ConfigureSecurity(Action<CronlynSecurityBuilder> configure)
    {
        if (_security.Count == 0)
        {
            CronlynConfiguration.Add(cronlyn => ApplySecurity(cronlyn));
        }

        _security.Add(configure);
    }

    public bool HasSecurity => _security.Count > 0;

    /// <summary>Calls <c>cronlyn.Security</c> with the scenario's rules and <paramref name="more"/>; does nothing when there are none.</summary>
    public void ApplySecurity(CronlynBuilder cronlyn, Action<CronlynSecurityBuilder>? more = null)
    {
        if (_security.Count > 0 || more is not null)
        {
            cronlyn.Security(s =>
            {
                more?.Invoke(s);
                _security.ForEach(c => c(s));
            });
        }
    }

    /// <summary>The configuration section given to <c>AddApiKeys</c>: key name → (hash, permissions). <see cref="ApiKeys"/>.Remove reloads it.</summary>
    public TestConfigurationProvider ApiKeys { get; } = new();

    /// <summary>The clear-text API keys of the scenario, by name (the configuration only holds their hashes).</summary>
    public Dictionary<string, string> ApiKeyValues { get; } = [];

    /// <summary>Claims added to the test agent's identity (roles, scopes).</summary>
    public List<Claim> AgentClaims { get; } = [];

    /// <summary>Every log line of the MCP host, at every level.</summary>
    public CapturingLoggerProvider McpLogs { get; } = new();
}

/// <summary>An in-memory configuration source whose keys can be removed, raising a reload as a reloadable file or vault would.</summary>
public sealed class TestConfigurationProvider : ConfigurationProvider, IConfigurationSource
{
    public IConfigurationProvider Build(IConfigurationBuilder builder) => this;

    public IConfigurationRoot Root => _root ??= new ConfigurationBuilder().Add(this).Build();

    private IConfigurationRoot? _root;

    public void Add(string name, string hash, string permissions)
    {
        Data[$"{name}:Hash"] = hash;
        Data[$"{name}:Permissions"] = permissions;
        OnReload();
    }

    public void Remove(string name)
    {
        foreach (var key in Data.Keys.Where(k => k.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            Data.Remove(key);
        }

        OnReload();
    }
}
