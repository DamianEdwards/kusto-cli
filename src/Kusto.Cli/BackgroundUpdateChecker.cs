using Microsoft.Extensions.Logging;
using NuGet.Versioning;

namespace Kusto.Cli;

internal sealed class BackgroundUpdateChecker(
    UpdateCheckCache cache,
    DetachedInstallResultStore installResults,
    ILogger logger)
{
    private const int MaxReasonLength = 400;

    private static readonly string[] Arguments = ["update", "--check", "--background"];

    public static BackgroundUpdateChecker? Create(ILogger logger)
    {
        if (UpdateService.IsDisabled || !BackgroundProcessLauncher.IsSupported)
        {
            return null;
        }

        return new BackgroundUpdateChecker(
            new UpdateCheckCache(AppPaths.GetUpdateCheckPath(), logger),
            new DetachedInstallResultStore(logger),
            logger);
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

    // A failed install of the version the cache announces already tells the user to update again, so it replaces
    // the announcement for that run.
    public string? GetNotice()
    {
        var currentText = VersionHelper.GetCurrentVersion();
        return CreateInstallFailureNotice(installResults.Consume(), currentText)
            ?? CreateNotice(cache.ReadVersion(), currentText);
    }

    internal static string? CreateNotice(string? availableText, string? currentText)
    {
        if (!VersionHelper.TryParse(availableText, out var available)
            || !VersionHelper.TryParse(currentText, out var current)
            || available <= current)
        {
            return null;
        }

        return $"A new version of kusto is available: {available.ToNormalizedString()}. Run '{GetUpdateCommand(available)}' to install it.";
    }

    internal static string? CreateInstallFailureNotice(DetachedInstallResult? result, string? currentText)
    {
        if (result is not { Success: false })
        {
            return null;
        }

        var hasTarget = VersionHelper.TryParse(result.Version, out var target);
        var hasCurrent = VersionHelper.TryParse(currentText, out var current);
        if (hasTarget && hasCurrent && target <= current)
        {
            // Something else installed that version since the failure.
            return null;
        }

        var subject = hasTarget
            ? $"The update to kusto {target.ToNormalizedString()}"
            : "The update";
        var installed = hasCurrent
            ? $"Version {current.ToNormalizedString()} is still installed."
            : "The previous version is still installed.";
        var command = hasTarget ? GetUpdateCommand(target) : "kusto update";
        return $"{subject} could not be installed: {FormatReason(result.Error)}{Environment.NewLine}{installed} Run '{command}' to try again.";
    }

    private static string GetUpdateCommand(NuGetVersion version)
        => version.IsPrerelease && !VersionHelper.IsDevBuild(version)
            ? "kusto update --pre-release"
            : "kusto update";

    private static string FormatReason(string? error)
    {
        var reason = string.Join(
            ' ',
            (error ?? string.Empty).Split(
                (char[]?)null,
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if (reason.Length == 0)
        {
            return "the installer didn't say why.";
        }

        if (reason.Length > MaxReasonLength)
        {
            reason = reason[..MaxReasonLength].TrimEnd() + "...";
        }

        return reason[^1] is '.' or '!' or '?' ? reason : reason + ".";
    }
}
