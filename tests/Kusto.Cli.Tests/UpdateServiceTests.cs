namespace Kusto.Cli.Tests;

public sealed class UpdateServiceTests
{
    [Fact]
    public void IsInstallInProgress_TreatsInstallationsThatNeverFinishedAsAbandoned()
    {
        var now = DateTimeOffset.UtcNow;

        Assert.True(UpdateService.IsInstallInProgress(Installing(now.AddMinutes(-9)), now));
        Assert.False(UpdateService.IsInstallInProgress(Installing(now.AddMinutes(-11)), now));
        Assert.False(UpdateService.IsInstallInProgress(Installing(now.AddHours(1)), now));
        Assert.False(UpdateService.IsInstallInProgress(Installing(null), now));
        Assert.False(UpdateService.IsInstallInProgress(
            new UpdateState { Status = UpdateStatus.Staged, LastAttemptTime = now },
            now));
    }

    private static UpdateState Installing(DateTimeOffset? started)
        => new() { Status = UpdateStatus.Installing, LastAttemptTime = started };
}
