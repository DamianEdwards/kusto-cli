using Microsoft.Extensions.Logging.Abstractions;

namespace Kusto.Cli.Tests;

public sealed class DetachedInstallResultStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        $"kusto-install-result-test-{Guid.NewGuid():N}");
    private readonly string _path;
    private readonly DetachedInstallResultStore _store;

    public DetachedInstallResultStoreTests()
    {
        Directory.CreateDirectory(_directory);
        _path = Path.Combine(_directory, "update-result.json");
        _store = new DetachedInstallResultStore(_path, NullLogger.Instance);
    }

    [Fact]
    public void Consume_ReturnsTheFailureTheInstallerRecordedAndRemovesIt()
    {
        File.WriteAllText(_path, """{"success":false,"version":"2.0.0","error":"Could not replace 'LICENSE'."}""");

        var result = _store.Consume();

        Assert.NotNull(result);
        Assert.False(result.Success);
        Assert.Equal("2.0.0", result.Version);
        Assert.Equal("Could not replace 'LICENSE'.", result.Error);
        Assert.False(File.Exists(_path));
        Assert.Null(_store.Consume());
    }

    [Fact]
    public void Consume_AcceptsTheUtf8SignatureWindowsPowerShellWrites()
    {
        File.WriteAllText(
            _path,
            """{"success":false,"version":"2.0.0","error":"Could not replace 'Café'."}""",
            new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        var result = _store.Consume();

        Assert.NotNull(result);
        Assert.Equal("Could not replace 'Café'.", result.Error);
    }

    [Fact]
    public void Consume_RemovesSuccessfulResultsWithoutAFailure()
    {
        File.WriteAllText(_path, """{"success":true,"version":"2.0.0","cacheResetError":null}""");

        var result = _store.Consume();

        Assert.NotNull(result);
        Assert.True(result.Success);
        Assert.False(File.Exists(_path));
    }

    [Fact]
    public void Consume_ReturnsNothingWhenNoInstallRecordedAResult()
    {
        Assert.Null(_store.Consume());
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[1, 2]")]
    public void Consume_RemovesUnreadableResults(string content)
    {
        File.WriteAllText(_path, content);

        Assert.Null(_store.Consume());
        Assert.False(File.Exists(_path));
    }

    [Fact]
    public void Discard_RemovesAnEarlierResultAndToleratesNone()
    {
        File.WriteAllText(_path, """{"success":false}""");

        DetachedInstallResultStore.Discard(_path);
        DetachedInstallResultStore.Discard(_path);

        Assert.False(File.Exists(_path));
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }
}
