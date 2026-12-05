namespace Cronlyn.Scripts;

/// <summary>How the Node.js jobs of the app run their scripts (<c>cronlyn.AddNodeJs</c>).</summary>
public sealed class NodeJsOptions
{
    /// <summary>The Node.js executable that runs each script with no other argument, looked up on <c>PATH</c>; <c>node</c> by default.</summary>
    public string NodePath { get; set; } = "node";

    /// <summary>How long a script has to exit after <c>SIGTERM</c> before its process tree is killed; 10 seconds by default.</summary>
    public TimeSpan StopGracePeriod { get; set; } = TimeSpan.FromSeconds(10);
}
