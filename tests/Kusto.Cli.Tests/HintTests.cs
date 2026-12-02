using Microsoft.Extensions.Logging.Abstractions;

namespace Kusto.Cli.Tests;

public sealed class HintTests : IDisposable
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-12-01T00:00:00Z");

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "kusto-hint-tests", Guid.NewGuid().ToString("N"));
    private readonly MutableTimeProvider _clock = new(Start);

    public HintTests() => Directory.CreateDirectory(_directory);

    private string StatePath => Path.Combine(_directory, "hint-state.json");
    private string ConfigPath => Path.Combine(_directory, "config.json");

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Theory]
    [InlineData(null, null, true)]
    [InlineData(null, "off", false)]
    [InlineData(null, "ON", true)]
    [InlineData("off", null, false)]
    [InlineData("off", "on", false)]
    [InlineData("on", "off", true)]
    [InlineData("bogus", "off", false)]
    [InlineData("bogus", "bogus", true)]
    [InlineData(" Off ", null, false)]
    public void IsEnabled_EnvironmentWinsOverConfigAndDefaultsOn(string? environmentValue, string? configValue, bool expected)
    {
        Assert.Equal(expected, HintSettings.IsEnabled(environmentValue, configValue));
    }

    [Fact]
    public async Task Emit_WritesPrefixedHintsWithoutAnsiAndCapsAtTwo()
    {
        var collector = new HintCollector(null);
        collector.Add(Hint("a", "first"));
        collector.Add(Hint("b", "second"));
        collector.Add(Hint("c", "third"));
        using var stderr = new StringWriter();

        await CreateEmitter().EmitAsync(collector, await CreateConfigStoreAsync(null), stderr, useAnsi: false, CancellationToken.None);

        Assert.Equal($"kusto hint: first{Environment.NewLine}kusto hint: second{Environment.NewLine}", stderr.ToString());
    }

    [Fact]
    public async Task Emit_UsesWarningColorOnlyWithAnsi()
    {
        var collector = new HintCollector(null);
        collector.Add(Hint("a", "first"));
        using var stderr = new StringWriter();

        await CreateEmitter().EmitAsync(collector, await CreateConfigStoreAsync(null), stderr, useAnsi: true, CancellationToken.None);

        Assert.Equal($"\u001b[33mkusto hint: first\u001b[0m{Environment.NewLine}", stderr.ToString());
    }

    [Theory]
    [InlineData("off", null)]
    [InlineData(null, "off")]
    public async Task Emit_WritesNothingWhenDisabled(string? environmentValue, string? configValue)
    {
        var collector = new HintCollector(null);
        collector.Add(Hint("a", "first"));
        using var stderr = new StringWriter();

        await CreateEmitter(environmentValue).EmitAsync(collector, await CreateConfigStoreAsync(configValue), stderr, false, CancellationToken.None);

        Assert.Equal(string.Empty, stderr.ToString());
        Assert.False(File.Exists(StatePath));
    }

    [Fact]
    public async Task Emit_EnvironmentOnOverridesConfigOff()
    {
        var collector = new HintCollector(null);
        collector.Add(Hint("a", "first"));
        using var stderr = new StringWriter();

        await CreateEmitter("on").EmitAsync(collector, await CreateConfigStoreAsync("off"), stderr, false, CancellationToken.None);

        Assert.Contains("kusto hint: first", stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Emit_ThrottlesPerHintAndScopeUsingClock()
    {
        var emitter = CreateEmitter();
        var config = await CreateConfigStoreAsync(null);

        Assert.Equal(["x"], await EmitAsync(emitter, config, Hint("notes", "x", scope: "db1", hours: 4)));
        _clock.Now = Start.AddHours(3);
        Assert.Empty(await EmitAsync(emitter, config, Hint("notes", "x", scope: "db1", hours: 4)));
        Assert.Equal(["y"], await EmitAsync(emitter, config, Hint("notes", "y", scope: "db2", hours: 4)));
        _clock.Now = Start.AddHours(4);
        Assert.Equal(["x"], await EmitAsync(emitter, config, Hint("notes", "x", scope: "db1", hours: 4)));
    }

    [Fact]
    public async Task Emit_ThrottledHintsDoNotCountTowardsLimit()
    {
        var emitter = CreateEmitter();
        var config = await CreateConfigStoreAsync(null);
        await EmitAsync(emitter, config, Hint("a", "a"));

        var shown = await EmitAsync(emitter, config, Hint("a", "a"), Hint("b", "b"), Hint("c", "c"));

        Assert.Equal(["b", "c"], shown);
    }

    [Fact]
    public async Task Emit_RecordsContextRunAndEvaluatesShouldShow()
    {
        var emitter = CreateEmitter();
        var config = await CreateConfigStoreAsync(null);
        var contextRun = new HintCollector(new DetectedAgent("claude"));
        contextRun.RecordContextRun();
        await emitter.EmitAsync(contextRun, config, TextWriter.Null, false, CancellationToken.None);

        var contextHint = Hint(HintIds.Context, "run context", hours: 0) with
        {
            ShouldShow = (state, now) => state.LastContextRunUtc is not { } last || now - last >= HintIds.ContextThrottle
        };

        _clock.Now = Start.AddHours(11);
        Assert.Empty(await EmitAsync(emitter, config, contextHint));
        _clock.Now = Start.AddHours(12);
        Assert.Equal(["run context"], await EmitAsync(emitter, config, contextHint));
    }

    [Fact]
    public void StateStore_PrunesEntriesOlderThanThirtyDays()
    {
        var store = new HintStateStore(StatePath, NullLogger.Instance);
        var now = Start.AddDays(40);
        var state = new HintState { LastContextRunUtc = Start };
        state.Shown["old"] = Start;
        state.Shown["recent"] = now.AddDays(-29);

        store.Write(state, now);

        var read = store.Read();
        Assert.Equal(["recent"], read.Shown.Keys);
        Assert.Null(read.LastContextRunUtc);
    }

    [Fact]
    public async Task Emit_IgnoresCorruptOrUnwritableState()
    {
        await File.WriteAllTextAsync(StatePath, "{ not json");
        var collector = new HintCollector(null);
        collector.Add(Hint("a", "first"));
        using var stderr = new StringWriter();

        await CreateEmitter().EmitAsync(collector, await CreateConfigStoreAsync(null), stderr, false, CancellationToken.None);
        Assert.Contains("kusto hint: first", stderr.ToString(), StringComparison.Ordinal);

        // A directory where the state file should be makes every write fail.
        var blockedPath = Path.Combine(_directory, "blocked");
        Directory.CreateDirectory(blockedPath);
        var blockedEmitter = new HintEmitter(new HintStateStore(blockedPath, NullLogger.Instance), _clock, _ => null, NullLogger.Instance);
        await blockedEmitter.EmitAsync(collector, await CreateConfigStoreAsync(null), TextWriter.Null, false, CancellationToken.None);
    }

    private HintEmitter CreateEmitter(string? environmentValue = null)
        => new(
            new HintStateStore(StatePath, NullLogger.Instance),
            _clock,
            name => name == HintSettings.EnvironmentVariable ? environmentValue : null,
            NullLogger.Instance);

    private async Task<FileConfigStore> CreateConfigStoreAsync(string? hints)
    {
        var store = new FileConfigStore(ConfigPath);
        await store.SaveAsync(new KustoConfig { Hints = hints }, CancellationToken.None);
        return store;
    }

    private static async Task<List<string>> EmitAsync(HintEmitter emitter, IConfigStore config, params CliHint[] hints)
    {
        var collector = new HintCollector(null);
        foreach (var hint in hints)
        {
            collector.Add(hint);
        }

        using var stderr = new StringWriter();
        await emitter.EmitAsync(collector, config, stderr, false, CancellationToken.None);
        return stderr.ToString()
            .Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line[HintEmitter.Prefix.Length..])
            .ToList();
    }

    private static CliHint Hint(string id, string text, string? scope = null, double hours = 1)
        => new(id, scope, text, TimeSpan.FromHours(hours));

    private sealed class MutableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}

[Collection("Console")]
public sealed class CliRunnerHintTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "kusto-hint-tests", Guid.NewGuid().ToString("N"));
    private readonly TimeProvider _clock = TimeProvider.System;

    public CliRunnerHintTests() => Directory.CreateDirectory(_directory);

    private string StatePath => Path.Combine(_directory, "hint-state.json");
    private string ConfigPath => Path.Combine(_directory, "config.json");

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Theory]
    [InlineData("on")]
    [InlineData("off")]
    public async Task RunAsync_WritesHintsToStderrOnlyAndKeepsStdoutIdentical(string hints)
    {
        var (exitCode, stdout, stderr) = await RunCommandAsync(hints, fail: false);

        Assert.Equal(0, exitCode);
        Assert.Equal($"hello{Environment.NewLine}", stdout);
        if (hints == "on")
        {
            Assert.Contains("kusto hint: try this", stderr, StringComparison.Ordinal);
        }
        else
        {
            Assert.DoesNotContain("kusto hint:", stderr, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task RunAsync_DoesNotEmitHintsWhenCommandFails()
    {
        var (exitCode, _, stderr) = await RunCommandAsync("on", fail: true);

        Assert.Equal(1, exitCode);
        Assert.DoesNotContain("kusto hint:", stderr, StringComparison.Ordinal);
    }

    private async Task<(int ExitCode, string Stdout, string Stderr)> RunCommandAsync(string hints, bool fail)
    {
        var originalOutput = Console.Out;
        var originalError = Console.Error;
        using var output = new StringWriter();
        using var error = new StringWriter();
        Console.SetOut(output);
        Console.SetError(error);
        try
        {
            var exitCode = await CliRunner.RunAsync(
                "human",
                null,
                (runtime, _) =>
                {
                    runtime.Hints.Add(new CliHint("test", null, "try this", TimeSpan.FromHours(1)));
                    return fail
                        ? throw new UserFacingException("boom")
                        : Task.FromResult(new CliOutput { Message = "hello" });
                },
                logLevel => CliRunner.CreateRuntime(
                    logLevel,
                    ConfigPath,
                    null,
                    Path.Combine(_directory, "kusto.log"),
                    new HintCollector(null),
                    logger => new HintEmitter(new HintStateStore(StatePath, logger), _clock, name => name == HintSettings.EnvironmentVariable ? hints : null, logger)),
                CancellationToken.None);
            return (exitCode, output.ToString(), error.ToString());
        }
        finally
        {
            Console.SetOut(originalOutput);
            Console.SetError(originalError);
        }
    }
}
