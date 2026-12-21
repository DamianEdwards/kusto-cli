using Microsoft.Extensions.Logging;

namespace Kusto.Cli;

internal sealed class BackgroundUpdateChecker(UpdateCheckCache cache, ILogger logger)
{
    private static readonly string[] Arguments = ["update", "--check", "--background"];

    public static BackgroundUpdateChecker? Create(ILogger logger)
    {
        if (UpdateService.IsDisabled || !BackgroundProcessLauncher.IsSupported)
        {
            return null;
        }

        return new BackgroundUpdateChecker(
            new UpdateCheckCache(AppPaths.GetUpdateCheckPath(), logger), logger);
    }

    public void TryStart()
    {
        if (!cache.IsDue(DateTimeOffset.UtcNow))
        {
            return;
        }

        BackgroundProcessLauncher.TryStart(logger, "background update check", Arguments);
    }

    internal static System.Diagnostics.ProcessStartInfo CreateStartInfo()
        => BackgroundProcessLauncher.CreateStartInfo(Arguments);

    public string? GetNotice()
        => CreateNotice(cache.ReadVersion(), VersionHelper.GetCurrentVersion());

    internal static string? CreateNotice(string? availableText, string? currentText)
    {
        if (!VersionHelper.TryParse(availableText, out var available)
            || !VersionHelper.TryParse(currentText, out var current)
            || available <= current)
        {
            return null;
        }

        var command = available.IsPrerelease && !VersionHelper.IsDevBuild(available)
            ? "kusto update --pre-release"
            : "kusto update";
        return $"A new version of kusto is available: {available.ToNormalizedString()}. Run '{command}' to install it.";
    }
}
