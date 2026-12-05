using System.Collections.ObjectModel;
using Cronlyn.Scripts;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn;

/// <summary>Registers Node.js jobs: a Node.js script run as a job, one supervised <c>node</c> process per execution.</summary>
public static class CronlynNodeJsExtensions
{
    private const string MissingCommandFix = "Install Node.js (https://nodejs.org/) on the host, or set node.NodePath to the Node.js executable in cronlyn.AddNodeJs.";

    /// <summary>Sets how the app's Node.js jobs run their scripts: the <c>node</c> executable and the grace period of a stopped script.</summary>
    public static CronlynBuilder AddNodeJs(this CronlynBuilder cronlyn, Action<NodeJsOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(cronlyn);
        var options = new NodeJsOptions();
        configure?.Invoke(options);
        cronlyn.Services.AddSingleton(options);
        return cronlyn;
    }

    /// <summary>
    /// Registers a job that runs a Node.js script as <c>node &lt;full path&gt;</c>, with the job's payload as JSON on standard input. Enqueue it by
    /// name. A relative path resolves against the content root; a script that does not exist stops the host at startup with <c>CRN-SCRIPT-NOT-FOUND</c>.
    /// </summary>
    public static CronlynBuilder AddNodeJsJob(this CronlynBuilder cronlyn, string name, string scriptPath, Action<JobBuilder>? configure = null)
        => ScriptRunner.AddJob(cronlyn, name, scriptPath, configure, (services, fullPath) =>
        {
            var node = services.GetService<NodeJsOptions>() ?? new NodeJsOptions();
            return new ScriptCommand(node.NodePath, [fullPath], node.StopGracePeriod, MissingCommandFix, ReadOnlyDictionary<string, string>.Empty);
        });
}
