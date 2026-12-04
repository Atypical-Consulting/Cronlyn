namespace Cronlyn.Specs.Support;

// Owned by the MCP work package.
public sealed partial class CronlynTestContext
{
    /// <summary>The permissions granted to the test agent ("jobs:write", "jobs:delete"); every authenticated agent has "jobs:read".</summary>
    public HashSet<string> AgentPermissions { get; } = [];
}
