using Microsoft.Extensions.Logging.Abstractions;

namespace Kusto.Cli.Tests;

public sealed class BackgroundUpdateCheckerTests
{
    [Theory]
    [InlineData(null, "1.0.0")]
    [InlineData("", "1.0.0")]
    [InlineData("invalid", "1.0.0")]
    [InlineData("2.0.0", "invalid")]
    [InlineData("1.0.0", "1.0.0")]
    [InlineData("1.0.0", "2.0.0")]
    [InlineData("2.0.0+different-build", "2.0.0+installed-build")]
    public void CreateNotice_IgnoresMissingInvalidAndObsoleteVersions(string? available, string current)
    {
        Assert.Null(BackgroundUpdateChecker.CreateNotice(available, current));
    }

    [Theory]
    [InlineData("2.0.0", "kusto update")]
    [InlineData("2.0.0-preview.1", "kusto update --pre-release")]
    [InlineData("2.0.0-dev.1", "kusto update")]
    public void CreateNotice_IncludesVersionAndMatchingUpdateCommand(string available, string command)
    {
        var notice = BackgroundUpdateChecker.CreateNotice(available, "1.0.0-dev.1");
        Assert.Equal(
            $"A new version of kusto is available: {available}. Run '{command}' to install it.",
            notice);
    }

    [Fact]
    public void CreateInstallFailureNotice_ExplainsWhatFailedAndHowToRetry()
    {
        var notice = BackgroundUpdateChecker.CreateInstallFailureNotice(
            new DetachedInstallResult
            {
                Version = "2.0.0",
                Error = "Could not replace 'LICENSE': The process cannot access the file because it is being used by another process."
            },
            "1.0.0");

        Assert.Equal(
            "The update to kusto 2.0.0 could not be installed: Could not replace 'LICENSE': The process cannot access the file because it is being used by another process."
                + Environment.NewLine
                + "Version 1.0.0 is still installed. Run 'kusto update' to try again.",
            notice);
    }

    [Fact]
    public void CreateInstallFailureNotice_UsesPreReleaseCommandForOfficialPrereleases()
    {
        var notice = BackgroundUpdateChecker.CreateInstallFailureNotice(
            new DetachedInstallResult { Version = "2.0.0-preview.1", Error = "Failed." },
            "1.0.0");

        Assert.Contains("Run 'kusto update --pre-release' to try again.", notice, StringComparison.Ordinal);
    }

    [Fact]
    public void CreateInstallFailureNotice_StillReportsFailuresWithoutAVersion()
    {
        var notice = BackgroundUpdateChecker.CreateInstallFailureNotice(
            new DetachedInstallResult { Error = "Failed." },
            "invalid");

        Assert.Equal(
            "The update could not be installed: Failed."
                + Environment.NewLine
                + "The previous version is still installed. Run 'kusto update' to try again.",
            notice);
    }

    [Theory]
    [InlineData("1.0.0")]
    [InlineData("2.0.0")]
    public void CreateInstallFailureNotice_IgnoresFailuresForVersionsThatAreNowInstalled(string current)
    {
        Assert.Null(BackgroundUpdateChecker.CreateInstallFailureNotice(
            new DetachedInstallResult { Version = "1.0.0", Error = "Failed." },
            current));
    }

    [Fact]
    public void CreateInstallFailureNotice_IgnoresMissingAndSuccessfulResults()
    {
        Assert.Null(BackgroundUpdateChecker.CreateInstallFailureNotice(null, "1.0.0"));
        Assert.Null(BackgroundUpdateChecker.CreateInstallFailureNotice(
            new DetachedInstallResult { Success = true, Version = "2.0.0" },
            "1.0.0"));
    }

    [Theory]
    [InlineData("Failed", "could not be installed: Failed.")]
    [InlineData("Failed!", "could not be installed: Failed!")]
    [InlineData("  First line.\r\n\r\n   Second   line  ", "could not be installed: First line. Second line.")]
    [InlineData(null, "could not be installed: the installer didn't say why.")]
    [InlineData("   ", "could not be installed: the installer didn't say why.")]
    public void CreateInstallFailureNotice_FormatsTheReasonOnOneLine(string? error, string expected)
    {
        var notice = BackgroundUpdateChecker.CreateInstallFailureNotice(
            new DetachedInstallResult { Version = "2.0.0", Error = error },
            "1.0.0");

        Assert.Contains(expected, notice, StringComparison.Ordinal);
    }

    [Fact]
    public void CreateInstallFailureNotice_LimitsTheReasonLength()
    {
        var notice = BackgroundUpdateChecker.CreateInstallFailureNotice(
            new DetachedInstallResult { Version = "2.0.0", Error = new string('x', 5000) },
            "1.0.0");

        Assert.NotNull(notice);
        Assert.True(notice.Length < 600, $"The notice was {notice.Length} characters long.");
        Assert.Contains("...", notice, StringComparison.Ordinal);
    }

    [Fact]
    public void GetNotice_ReportsAFailedInstallOnceThenTheAvailableUpdate()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"kusto-update-notice-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var resultPath = Path.Combine(directory, "update-result.json");
            var cache = new UpdateCheckCache(Path.Combine(directory, "update-check"), NullLogger.Instance);
            Assert.True(cache.Save("999.0.0", DateTimeOffset.UtcNow));
            var checker = new BackgroundUpdateChecker(
                cache,
                new DetachedInstallResultStore(resultPath, NullLogger.Instance),
                NullLogger.Instance);

            File.WriteAllText(resultPath, """{"success":false,"version":"999.0.0","error":"Could not replace 'LICENSE'."}""");
            var failure = checker.GetNotice();
            var announcement = checker.GetNotice();

            Assert.StartsWith("The update to kusto 999.0.0 could not be installed: Could not replace 'LICENSE'.", failure, StringComparison.Ordinal);
            Assert.Equal(
                "A new version of kusto is available: 999.0.0. Run 'kusto update' to install it.",
                announcement);
            Assert.False(File.Exists(resultPath));

            File.WriteAllText(resultPath, """{"success":true,"version":"999.0.0"}""");
            Assert.Equal(announcement, checker.GetNotice());
            Assert.False(File.Exists(resultPath));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void CreateStartInfo_IsSilentAndUsesBackgroundCheck()
    {
        var info = BackgroundUpdateChecker.CreateStartInfo();
        Assert.Equal(Environment.ProcessPath, info.FileName);
        Assert.Equal(["update", "--check", "--background"], info.ArgumentList);
        Assert.False(info.UseShellExecute);
        Assert.True(info.CreateNoWindow);
        Assert.True(info.StartDetached);
        Assert.NotNull(info.InheritedHandles);
        Assert.Empty(info.InheritedHandles);
        Assert.False(info.RedirectStandardInput);
        Assert.False(info.RedirectStandardOutput);
        Assert.False(info.RedirectStandardError);
    }
}
