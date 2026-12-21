using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using Microsoft.Extensions.Logging;

namespace Kusto.Cli;

/// <summary>
/// Starts a detached <c>kusto</c> child process (the background update check or telemetry sender) and never waits
/// for it. The child has no console, its standard handles go to the null device, and it inherits no other handles,
/// so a caller capturing this process's output (a script or AI agent reading a pipe) never waits for the child.
/// Background work only runs from the published CLI, never when hosted by <c>dotnet</c> (for example under tests).
/// </summary>
internal static class BackgroundProcessLauncher
{
    public static bool IsSupported
        => Assembly.GetEntryAssembly() == typeof(BackgroundProcessLauncher).Assembly
            && !string.IsNullOrWhiteSpace(Environment.ProcessPath)
            && !string.Equals(
                Path.GetFileNameWithoutExtension(Environment.ProcessPath),
                "dotnet",
                StringComparison.OrdinalIgnoreCase);

    public static ProcessStartInfo CreateStartInfo(IEnumerable<string> arguments)
        => new(Environment.ProcessPath!, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            // Detached processes get null standard handles; with an empty list they inherit nothing else, such as
            // the inheritable pipe handles this process received as its own standard output and error.
            StartDetached = true,
            InheritedHandles = []
        };

    public static void TryStart(ILogger logger, string description, params string[] arguments)
    {
        if (!IsSupported)
        {
            return;
        }

        try
        {
            Process.StartAndForget(CreateStartInfo(arguments));
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException or PlatformNotSupportedException)
        {
            logger.LogDebug(ex, "Could not start {Description}", description);
        }
    }
}
