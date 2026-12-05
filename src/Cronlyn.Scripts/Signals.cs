using System.Runtime.InteropServices;

namespace Cronlyn.Scripts;

/// <summary>Sends <c>SIGTERM</c> on Unix through libc's <c>kill</c> (a <see cref="LibraryImportAttribute"/>: NativeAOT and trim safe).</summary>
internal static partial class Signals
{
    private const int SigTerm = 15;

    /// <summary>True when the signal was sent; false when it could not be (the caller then kills the process).</summary>
    internal static bool Terminate(int processId)
    {
        try
        {
            return Kill(processId, SigTerm) == 0;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int Kill(int pid, int signal);
}
