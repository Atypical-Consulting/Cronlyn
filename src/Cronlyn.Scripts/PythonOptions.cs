namespace Cronlyn.Scripts;

/// <summary>How the Python jobs of the app run their scripts (<c>cronlyn.AddPython</c>).</summary>
public sealed class PythonOptions
{
    /// <summary>A Python executable that runs the scripts directly, without uv; null (the default) runs them with <c>uv run --script</c>.</summary>
    public string? Interpreter { get; set; }

    /// <summary>The uv executable, looked up on <c>PATH</c>; <c>uv</c> by default.</summary>
    public string UvPath { get; set; } = "uv";

    /// <summary>How long a script has to exit after <c>SIGTERM</c> before its process tree is killed; 10 seconds by default.</summary>
    public TimeSpan StopGracePeriod { get; set; } = TimeSpan.FromSeconds(10);
}
