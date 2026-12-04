namespace Cronlyn.Specs.Steps.Mcp;

/// <summary>MCP work package: MCPServer. Add more files in this folder as needed. See STEPS.md.</summary>
[Binding]
public sealed class McpSteps(CronlynTestContext context)
{
    public CronlynTestContext Context { get; } = context;
}
