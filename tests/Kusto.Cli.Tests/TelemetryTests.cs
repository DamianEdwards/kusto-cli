using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Azure.Core.Pipeline;
using Azure.Identity;
using Azure.Monitor.OpenTelemetry.Exporter;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;

namespace Kusto.Cli.Tests;

public sealed class TelemetrySettingsTests
{
    [Theory]
    [InlineData("1", true)]
    [InlineData("true", true)]
    [InlineData("TRUE", true)]
    [InlineData("True", true)]
    [InlineData(" YES ", true)]
    [InlineData("on", true)]
    [InlineData("0", false)]
    [InlineData("false", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OptOut_HonorsTruthyValuesForBothVariables(string? value, bool optedOut)
    {
        foreach (var name in new[] { AppIdentity.TelemetryOptOutEnvVar, AppIdentity.DoNotTrackEnvVar })
        {
            var settings = TelemetrySettings.Create(n => n == name ? value : null, "InstrumentationKey=x", null);

            Assert.Equal(optedOut, settings.IsOptedOut);
            Assert.Equal(optedOut ? name : null, settings.OptOutVariable);
            Assert.Equal(!optedOut, settings.IsTrackingActive);
        }
    }

    [Theory]
    [InlineData("90", null, 90, false)]
    [InlineData("3", null, 60, false)]
    [InlineData(null, null, 60, false)]
    [InlineData("90", "1", 1, true)]
    [InlineData("90", "0", 1, true)]
    [InlineData("90", "abc", 90, false)]
    public void SendInterval_UsesBuildValueThenClampedOverride(string? build, string? overrideValue, int expectedMinutes, bool overridden)
    {
        var settings = TelemetrySettings.Create(
            name => name == AppIdentity.TelemetrySendIntervalEnvVar ? overrideValue : null,
            null,
            build);

        Assert.Equal(TimeSpan.FromMinutes(expectedMinutes), settings.SendInterval);
        Assert.Equal(overridden, settings.SendIntervalOverridden);
    }

    [Fact]
    public void Tracking_RequiresEmbeddedConnectionString()
    {
        var settings = TelemetrySettings.Create(_ => null, "  ", null);

        Assert.False(settings.IsTrackingConfigured);
        Assert.False(settings.IsTrackingActive);
    }

    [Fact]
    public void DevSignals_AreEnabledPerSignalEndpointAndExporter()
    {
        Assert.Equal(DevTelemetrySignals.None, TelemetrySettings.GetDevSignals(_ => null));
        Assert.Equal(
            DevTelemetrySignals.Traces | DevTelemetrySignals.Metrics | DevTelemetrySignals.Logs,
            TelemetrySettings.GetDevSignals(Env(("OTEL_EXPORTER_OTLP_ENDPOINT", "http://localhost:4317"))));
        Assert.Equal(
            DevTelemetrySignals.Traces,
            TelemetrySettings.GetDevSignals(Env(("OTEL_EXPORTER_OTLP_TRACES_ENDPOINT", "http://localhost:4318/v1/traces"))));
        Assert.Equal(
            DevTelemetrySignals.Traces | DevTelemetrySignals.Logs,
            TelemetrySettings.GetDevSignals(Env(("OTEL_EXPORTER_OTLP_ENDPOINT", "http://localhost:4317"), ("OTEL_METRICS_EXPORTER", "none"))));
        Assert.Equal(
            DevTelemetrySignals.None,
            TelemetrySettings.GetDevSignals(Env(("OTEL_EXPORTER_OTLP_ENDPOINT", "http://localhost:4317"), ("OTEL_SDK_DISABLED", "TRUE"))));
    }

    [Fact]
    public void DevSignals_AreIndependentOfUsageOptOut()
    {
        var settings = TelemetrySettings.Create(
            Env((AppIdentity.TelemetryOptOutEnvVar, "1"), ("OTEL_EXPORTER_OTLP_LOGS_ENDPOINT", "http://localhost:4318/v1/logs")),
            "InstrumentationKey=x",
            null);

        Assert.True(settings.IsOptedOut);
        Assert.Equal(DevTelemetrySignals.Logs, settings.DevSignals);
    }

    internal static Func<string, string?> Env(params (string Name, string Value)[] values)
        => name => values.FirstOrDefault(value => value.Name == name).Value;
}

public sealed class TelemetryStorageTests : IDisposable
{
    private readonly TelemetryTestDirectory _directory = new();
    private readonly MutableTimeProvider _clock = new(new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero));

    public void Dispose() => _directory.Dispose();

    [Fact]
    public void IdStore_CreatesOnceThenReusesTheSameId()
    {
        var store = new TelemetryIdStore(_directory.File("telemetry-id"), NullLogger.Instance);

        var created = store.GetOrCreate();
        var reused = store.GetOrCreate();

        Assert.Equal(TelemetryIdOrigin.Created, created?.Origin);
        Assert.Equal(TelemetryIdOrigin.Existing, reused?.Origin);
        Assert.Equal(created?.Value, reused?.Value);
        Assert.Equal(created?.Value.ToString("D"), File.ReadAllText(store.Path));
    }

    [Fact]
    public async Task IdStore_ParallelCreationYieldsOneIdAndOneCreator()
    {
        var path = _directory.File("telemetry-id");
        var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(
            () => new TelemetryIdStore(path, NullLogger.Instance).GetOrCreate())));

        Assert.All(results, result => Assert.NotNull(result));
        Assert.Single(results, result => result!.Value.Origin == TelemetryIdOrigin.Created);
        Assert.Single(results.Select(result => result!.Value.Value).Distinct());
    }

    [Fact]
    public void IdStore_ReplacesCorruptIdWithoutCountingAsFirstRun()
    {
        var path = _directory.File("telemetry-id");
        File.WriteAllText(path, "not-a-guid");

        var result = new TelemetryIdStore(path, NullLogger.Instance).GetOrCreate();

        Assert.Equal(TelemetryIdOrigin.Existing, result?.Origin);
        Assert.Equal(result?.Value.ToString("D"), File.ReadAllText(path));
    }

    [Fact]
    public void IdStore_UnwritableProfileDisablesTracking()
    {
        // A directory where the ID file should be can be neither read nor replaced.
        var path = _directory.File("telemetry-id");
        Directory.CreateDirectory(path);

        Assert.Null(new TelemetryIdStore(path, NullLogger.Instance).GetOrCreate());
    }

    [Fact]
    public void Session_IsReusedWhileActiveAndRotatesAfterIdleOrMaxDuration()
    {
        var session = new TelemetrySessionStore(_directory.File("session"), _clock, NullLogger.Instance);

        var first = session.Touch();
        _clock.Now += TimeSpan.FromMinutes(29);
        Assert.Equal(first, session.Touch());

        _clock.Now += TimeSpan.FromMinutes(31);
        var afterIdle = session.Touch();
        Assert.NotEqual(first, afterIdle);

        for (var elapsed = TimeSpan.Zero; elapsed < TimeSpan.FromHours(24); elapsed += TimeSpan.FromMinutes(20))
        {
            _clock.Now += TimeSpan.FromMinutes(20);
            Assert.Equal(afterIdle, session.Touch());
        }

        _clock.Now += TimeSpan.FromMinutes(20);
        Assert.NotEqual(afterIdle, session.Touch());
    }

    [Fact]
    public void Session_CorruptFileStartsNewSessionAndDeleteRemovesIt()
    {
        var path = _directory.File("session");
        File.WriteAllText(path, "{");
        var session = new TelemetrySessionStore(path, _clock, NullLogger.Instance);

        Assert.NotEqual(Guid.Empty, session.Touch());
        session.Delete();

        Assert.False(File.Exists(path));
    }

    [Theory]
    [InlineData("""{"tid":"72f988bf-86f1-41af-91ab-2d7cd011db47"}""", true)]
    [InlineData("""{"tid":"72f988bf-86f1-41af-91ab-2d7cd011db47","idp":"https://sts.windows.net/11111111-2222-3333-4444-555555555555/"}""", false)]
    [InlineData("""{"tid":"11111111-2222-3333-4444-555555555555","idp":"https://sts.windows.net/72f988bf-86f1-41af-91ab-2d7cd011db47/"}""", true)]
    [InlineData("""{"tid":"72f988bf-86f1-41af-91ab-2d7cd011db47","idp":"live.com"}""", false)]
    [InlineData("""{"tid":"11111111-2222-3333-4444-555555555555"}""", false)]
    [InlineData("""{"aud":"https://kusto.kusto.windows.net"}""", null)]
    public void Classifier_UsesHomeTenantFromIdpOrTid(string payload, bool? expected)
    {
        Assert.Equal(expected, TelemetryAccountClassifier.Classify(Jwt(payload)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-jwt")]
    [InlineData("a.!!!.c")]
    [InlineData("a.bnVsbA.c")]
    public void Classifier_IgnoresMalformedTokens(string token)
    {
        var classifier = CreateClassifier();

        Assert.Null(TelemetryAccountClassifier.Classify(token));
        classifier.Observe(token);
        Assert.Null(classifier.Read());
        Assert.False(File.Exists(classifier.Path));
    }

    [Fact]
    public void Classifier_KeepsMicrosoftForThirtyDaysAndStoresOnlyTheBoolean()
    {
        CreateClassifier().Observe(MicrosoftToken);
        Assert.True(CreateClassifier().Read());
        using (var document = JsonDocument.Parse(File.ReadAllText(_directory.File("classification"))))
        {
            Assert.Equal(["microsoftInternal", "observedAt"], document.RootElement.EnumerateObject().Select(p => p.Name).Order());
        }

        _clock.Now += TimeSpan.FromDays(29);
        CreateClassifier().Observe(CustomerToken);
        Assert.True(CreateClassifier().Read());

        _clock.Now += TimeSpan.FromDays(2);
        CreateClassifier().Observe(CustomerToken);
        Assert.False(CreateClassifier().Read());
    }

    [Fact]
    public void Classifier_RewritesUnchangedObservationAtMostDaily()
    {
        CreateClassifier().Observe(MicrosoftToken);
        var firstObservedAt = ReadObservedAt();

        _clock.Now += TimeSpan.FromHours(23);
        CreateClassifier().Observe(MicrosoftToken);
        Assert.Equal(firstObservedAt, ReadObservedAt());

        _clock.Now += TimeSpan.FromHours(2);
        CreateClassifier().Observe(MicrosoftToken);
        Assert.Equal(_clock.Now, ReadObservedAt());
    }

    [Fact]
    public async Task ClassifyingTokenProvider_NeverChangesTheTokenWhenClassificationFails()
    {
        // The classification file can't be written because a directory is in the way.
        var path = _directory.File("classification");
        Directory.CreateDirectory(path);
        var provider = new ClassifyingTokenProvider(
            new StaticTokenProvider(MicrosoftToken),
            new TelemetryAccountClassifier(path, _clock, NullLogger.Instance));

        Assert.Equal(MicrosoftToken, await provider.GetTokenAsync(new ResolvedCluster(null, "https://help.kusto.windows.net", new ClusterAuthentication()), CancellationToken.None));
    }

    [Fact]
    public void Queue_DueCheckUsesLastSendTime()
    {
        var queue = new TelemetryQueue(_directory.File("telemetry"), TimeProvider.System, NullLogger.Instance);
        var interval = TimeSpan.FromMinutes(60);

        Assert.True(queue.IsSendDue(interval));
        Assert.True(queue.TouchLastSend());
        Assert.False(queue.IsSendDue(interval));

        File.SetLastWriteTimeUtc(queue.LastSendPath, DateTime.UtcNow.AddMinutes(-61));
        Assert.True(queue.IsSendDue(interval));

        File.SetLastWriteTimeUtc(queue.LastSendPath, DateTime.UtcNow.AddDays(1));
        Assert.True(queue.IsSendDue(interval));
    }

    [Fact]
    public void Queue_DropsTheOldestBatchToMakeRoomWhenFull()
    {
        var queue = new TelemetryQueue(_directory.File("telemetry"), _clock, NullLogger.Instance);
        Directory.CreateDirectory(queue.PendingDirectory);
        for (var i = 0; i < TelemetryQueue.MaxPendingEvents; i++)
        {
            File.WriteAllText(Path.Combine(queue.PendingDirectory, $"{i:D5}.json"), "{}");
        }

        var usageEvent = TelemetryTestData.CreateEvent(_clock.Now);
        Assert.True(queue.TryEnqueue(usageEvent));

        var names = queue.GetPendingFiles().Select(Path.GetFileName).ToList();
        Assert.Equal(TelemetryQueue.MaxPendingEvents - TelemetryQueue.EvictionBatchSize + 1, names.Count);
        Assert.Equal($"{TelemetryQueue.EvictionBatchSize:D5}.json", names[0]);
        Assert.Contains(names, name => name!.Contains(usageEvent.EventId.ToString("N"), StringComparison.Ordinal));
    }

    private const string MicrosoftToken = "eyJhbGciOiJub25lIn0.eyJ0aWQiOiI3MmY5ODhiZi04NmYxLTQxYWYtOTFhYi0yZDdjZDAxMWRiNDcifQ.sig";

    private static readonly string CustomerToken = Jwt("""{"tid":"11111111-2222-3333-4444-555555555555"}""");

    private TelemetryAccountClassifier CreateClassifier()
        => new(_directory.File("classification"), _clock, NullLogger.Instance);

    private DateTimeOffset ReadObservedAt()
        => JsonSerializer.Deserialize(
            File.ReadAllText(_directory.File("classification")),
            KustoJsonSerializerContext.Default.TelemetryClassificationState)!.ObservedAt;

    internal static string Jwt(string payload)
        => $"{Base64Url("""{"alg":"none"}""")}.{Base64Url(payload)}.sig";

    private static string Base64Url(string value)
        => Convert.ToBase64String(Encoding.UTF8.GetBytes(value)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed class StaticTokenProvider(string token) : ITokenProvider
    {
        public Task<string> GetTokenAsync(ResolvedCluster cluster, CancellationToken cancellationToken) => Task.FromResult(token);
    }
}

public sealed class TelemetryOutcomeTests
{
    public static TheoryData<Exception, bool, string> Cases => new()
    {
        { new UserFacingException("x", new KustoServiceErrorException(400, null)), false, CommandOutcomes.ServiceError },
        { new UserFacingException("x", new TaskCanceledException()), false, CommandOutcomes.Timeout },
        { new UserFacingException("x", new CredentialUnavailableException("x")), false, CommandOutcomes.AuthError },
        { new UserFacingException("x"), false, CommandOutcomes.UserError },
        { new CredentialUnavailableException("x"), false, CommandOutcomes.AuthError },
        { new AuthenticationFailedException("x"), false, CommandOutcomes.AuthError },
        { new HttpRequestException("x"), false, CommandOutcomes.NetworkError },
        { new TaskCanceledException(), false, CommandOutcomes.Timeout },
        { new OperationCanceledException(), true, CommandOutcomes.Cancelled },
        { new InvalidOperationException("x"), false, CommandOutcomes.UnexpectedError },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void Categorize_MapsExceptionTypesToFixedOutcomes(Exception exception, bool cancellationRequested, string expected)
    {
        Assert.Equal(expected, ErrorMapper.Categorize(exception, cancellationRequested));
    }

    [Theory]
    [InlineData(new[] { "table", "list", "--filter", "secret-table" }, "table list")]
    [InlineData(new[] { "note", "list" }, "notes list")]
    [InlineData(new[] { "query", "StormEvents | take 1", "--cluster", "help" }, "query")]
    [InlineData(new[] { "table", "list", "--no-such-option" }, null)]
    [InlineData(new string[0], null)]
    public void GetCommandName_UsesCanonicalCommandNamesOnly(string[] args, string? expected)
    {
        var parseResult = CommandFactory.CreateRootCommand().Parse(args);

        Assert.Equal(expected, CliTelemetry.GetCommandName(parseResult));
    }
}

public sealed class CliTelemetryTests : IDisposable
{
    private static readonly TelemetrySettings ActiveSettings =
        TelemetrySettings.Create(_ => null, "InstrumentationKey=00000000-0000-0000-0000-000000000001", null);

    private readonly TelemetryTestDirectory _directory = new();
    private readonly StringWriter _stderr = new();
    private readonly List<string[]> _launches = [];
    private readonly TelemetryStorage _storage;

    public CliTelemetryTests()
    {
        _storage = new TelemetryStorage(_directory.File("telemetry-id"), _directory.File("telemetry"), TimeProvider.System, NullLogger.Instance);
    }

    public void Dispose()
    {
        _stderr.Dispose();
        _directory.Dispose();
    }

    [Fact]
    public void FirstTrackedRun_ShowsNoticeOnStderrAndRecordsNothing()
    {
        RunCommand(Create(ActiveSettings));

        var notice = _stderr.ToString();
        Assert.Contains("kusto: Telemetry", notice, StringComparison.Ordinal);
        Assert.Contains("KUSTO_CLI_TELEMETRY_OPT_OUT=1", notice, StringComparison.Ordinal);
        Assert.Contains("DO_NOT_TRACK=1", notice, StringComparison.Ordinal);
        Assert.Contains(AppIdentity.PrivacyPolicyUrl, notice, StringComparison.Ordinal);
        Assert.Contains("at most once an hour", notice, StringComparison.Ordinal);
        Assert.True(File.Exists(_storage.Ids.Path));
        Assert.Empty(_storage.Queue.GetPendingFiles());
        Assert.Empty(_launches);

        _stderr.GetStringBuilder().Clear();
        RunCommand(Create(ActiveSettings));
        Assert.Empty(_stderr.ToString());
        Assert.Single(_storage.Queue.GetPendingFiles());
    }

    [Theory]
    [InlineData(LogLevel.None)]
    [InlineData(LogLevel.Warning)]
    [InlineData(LogLevel.Debug)]
    public void LaterRun_QueuesOneAllowListedEventRegardlessOfLogLevel(LogLevel logLevel)
    {
        var id = _storage.Ids.GetOrCreate()!.Value.Value;

        RunCommand(Create(ActiveSettings), CommandOutcomes.UserError, logLevel);

        var file = Assert.Single(_storage.Queue.GetPendingFiles());
        using var document = JsonDocument.Parse(File.ReadAllText(file));
        var properties = document.RootElement.EnumerateObject().Select(p => p.Name).ToHashSet();
        Assert.Subset(TelemetryTestData.QueueFileProperties.ToHashSet(), properties);
        var usageEvent = JsonSerializer.Deserialize(File.ReadAllText(file), KustoJsonSerializerContext.Default.QueuedUsageEvent)!;
        Assert.Equal("table list", usageEvent.CommandName);
        Assert.Equal(CommandOutcomes.UserError, usageEvent.CommandOutcome);
        Assert.Equal(id, usageEvent.TrackingId);
        Assert.Equal("none", usageEvent.AgentName);
        Assert.NotEqual(Guid.Empty, usageEvent.SessionId);
        Assert.True(usageEvent.IsValid(DateTimeOffset.UtcNow));
        Assert.Empty(_stderr.ToString());
        Assert.Equal([CliTelemetry.SendArguments], _launches);
    }

    [Fact]
    public void LaterRun_DoesNotStartSenderBeforeIntervalElapses()
    {
        _storage.Ids.GetOrCreate();
        _storage.Queue.TouchLastSend();

        RunCommand(Create(ActiveSettings));

        Assert.Single(_storage.Queue.GetPendingFiles());
        Assert.Empty(_launches);
    }

    [Fact]
    public void LaterRun_RecordsTheCachedMicrosoftClassificationAndAgentName()
    {
        _storage.Ids.GetOrCreate();
        _storage.Classifier.Observe(TelemetryStorageTests.Jwt("""{"tid":"72f988bf-86f1-41af-91ab-2d7cd011db47"}"""));

        RunCommand(Create(ActiveSettings, TelemetrySettingsTests.Env(("CLAUDECODE", "1"))));

        var usageEvent = TelemetryTestData.ReadSingle(_storage.Queue);
        Assert.True(usageEvent.MicrosoftInternal);
        Assert.Equal("claude", usageEvent.AgentName);
    }

    [Fact]
    public void OptedOutRun_PurgesQueuedDataAndRecordsNothing()
    {
        _storage.Ids.GetOrCreate();
        RunCommand(Create(ActiveSettings));
        Assert.True(File.Exists(_storage.Session.Path));
        _launches.Clear();

        var optedOut = TelemetrySettings.Create(TelemetrySettingsTests.Env((AppIdentity.DoNotTrackEnvVar, "1")), ActiveSettings.ConnectionString, null);
        RunCommand(Create(optedOut));

        Assert.False(Directory.Exists(_storage.Queue.PendingDirectory));
        Assert.False(File.Exists(_storage.Session.Path));
        Assert.Empty(_launches);
        Assert.Empty(_stderr.ToString());
    }

    [Fact]
    public void UnconfiguredBuildOrUntrackedCommand_NeverCreatesAnIdOrPrints()
    {
        RunCommand(Create(TelemetrySettings.Create(_ => null, null, null)));
        RunCommand(Create(ActiveSettings, commandName: null));

        Assert.False(File.Exists(_storage.Ids.Path));
        Assert.Empty(_stderr.ToString());
        Assert.Empty(_launches);
    }

    [Fact]
    public void UnconfiguredBuild_WritesNothingEvenWhenTheProfileHasATrackingId()
    {
        // A profile shared with an official build already has an ID; an unconfigured build must still store nothing.
        _storage.Ids.GetOrCreate();
        var idBefore = File.ReadAllText(_storage.Ids.Path);
        var unconfigured = TelemetrySettings.Create(_ => null, null, null);

        var first = Create(unconfigured);
        RunCommand(first);
        RunCommand(Create(unconfigured));

        Assert.False(first.IsTrackingArmed);
        var inner = new NullTokenProvider();
        Assert.Same(inner, first.WrapTokenProvider(inner));
        Assert.Equal(idBefore, File.ReadAllText(_storage.Ids.Path));
        Assert.False(Directory.Exists(_storage.Queue.PendingDirectory));
        Assert.False(File.Exists(_storage.Session.Path));
        Assert.False(File.Exists(_storage.Classifier.Path));
        Assert.Empty(_stderr.ToString());
        Assert.Empty(_launches);
    }

    [Fact]
    public void ClassifierIsOnlyWiredWhenTrackingIsArmed()
    {
        var inner = new NullTokenProvider();
        var firstRun = Create(ActiveSettings);
        firstRun.BeginTrackedCommand();
        Assert.Same(inner, firstRun.WrapTokenProvider(inner));

        var armed = Create(ActiveSettings);
        armed.BeginTrackedCommand();
        Assert.IsType<ClassifyingTokenProvider>(armed.WrapTokenProvider(inner));
    }

    [Fact]
    public void UsageQueueProvider_CapturesOnlyTheUsageCategoryAndItsFields()
    {
        var records = new List<(string Name, string Outcome)>();
        using (var loggerFactory = LoggingFactoryBuilder.Create(
            LogLevel.None,
            _directory.File("kusto.log"),
            new StringWriter(),
            builder => UsageQueueLoggerProvider.Register(builder, (name, outcome) => records.Add((name, outcome)))))
        {
            List<KeyValuePair<string, object?>> state =
            [
                new(UsageEvents.CommandNameKey, "query"),
                new(UsageEvents.CommandOutcomeKey, CommandOutcomes.Success),
                new("Query", "StormEvents | take 10")
            ];
            loggerFactory.CreateLogger("kusto").Log(LogLevel.Critical, default, state, null, static (_, _) => string.Empty);
            loggerFactory.CreateLogger(UsageEvents.CategoryName).Log(LogLevel.Information, default, state, null, static (_, _) => string.Empty);
        }

        Assert.Equal([("query", CommandOutcomes.Success)], records);
    }

    [Fact]
    public async Task CliRunner_RecordsTheCommandOutcomeThroughTheUsageLog()
    {
        _storage.Ids.GetOrCreate();
        var telemetry = Create(ActiveSettings);
        CliTelemetry.Current = telemetry;
        var originalError = Console.Error;
        var originalOutput = Console.Out;
        Console.SetError(TextWriter.Null);
        Console.SetOut(TextWriter.Null);
        try
        {
            var exitCode = await CliRunner.RunAsync(
                "human",
                null,
                (_, _) => throw new UserFacingException("boom", new KustoServiceErrorException(500, null)),
                logLevel => CliRunner.CreateRuntime(logLevel, _directory.File("config.json"), new StringWriter(), _directory.File("kusto.log")),
                CancellationToken.None);
            Assert.Equal(1, exitCode);
        }
        finally
        {
            Console.SetError(originalError);
            Console.SetOut(originalOutput);
            CliTelemetry.Current = null!;
        }

        Assert.Equal(CommandOutcomes.ServiceError, TelemetryTestData.ReadSingle(_storage.Queue).CommandOutcome);
    }

    private CliTelemetry Create(TelemetrySettings settings, Func<string, string?>? environment = null, string? commandName = "table list")
        => new(settings, commandName, null, new CliTelemetryOptions
        {
            CreateStorage = _ => _storage,
            GetEnvironmentVariable = environment ?? (_ => null),
            StandardError = _stderr,
            UseAnsi = () => false,
            LaunchBackground = (_, arguments) => _launches.Add(arguments)
        });

    private void RunCommand(CliTelemetry telemetry, string outcome = CommandOutcomes.Success, LogLevel logLevel = LogLevel.Information)
    {
        telemetry.BeginTrackedCommand();
        using var loggerFactory = LoggingFactoryBuilder.Create(logLevel, _directory.File("kusto.log"), new StringWriter(), telemetry.ConfigureLogging);
        telemetry.CommandCompleted(loggerFactory, outcome);
    }

    private sealed class NullTokenProvider : ITokenProvider
    {
        public Task<string> GetTokenAsync(ResolvedCluster cluster, CancellationToken cancellationToken) => Task.FromResult(string.Empty);
    }
}

public sealed class TelemetrySenderTests : IDisposable
{
    private static readonly TelemetrySettings ActiveSettings =
        TelemetrySettings.Create(_ => null, "InstrumentationKey=00000000-0000-0000-0000-000000000001", null);

    private readonly TelemetryTestDirectory _directory = new();
    private readonly TelemetryStorage _storage;

    public TelemetrySenderTests()
    {
        _storage = new TelemetryStorage(_directory.File("telemetry-id"), _directory.File("telemetry"), TimeProvider.System, NullLogger.Instance);
    }

    public void Dispose() => _directory.Dispose();

    [Fact]
    public void Send_ReplaysEventsWithOriginalTimestampAndDeletesThemOnSuccess()
    {
        var queued = TelemetryTestData.CreateEvent(DateTimeOffset.UtcNow.AddHours(-2));
        Assert.True(_storage.Queue.TryEnqueue(queued));
        var exporter = new RecordingExporter(ExportResult.Success);

        var result = CreateSender(exporter).Send(background: true, TimeSpan.FromSeconds(30));

        Assert.Equal(TelemetrySendStatus.Sent, result.Status);
        Assert.Equal(1, result.Sent);
        Assert.Empty(_storage.Queue.GetPendingFiles());
        Assert.NotNull(_storage.Queue.GetLastSendAttempt());
        var record = Assert.Single(exporter.Records);
        Assert.Equal(queued.Timestamp.UtcDateTime, record.Timestamp);
        Assert.Equal(TelemetryTestData.ExportedAttributes, record.Attributes.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("cli.command", record.Attributes["microsoft.custom_event.name"]);
        Assert.Equal(queued.TrackingId.ToString("D"), record.Attributes["enduser.pseudo.id"]);
        Assert.Equal(queued.SessionId.ToString("D"), record.Attributes["microsoft.session.id"]);
        Assert.Equal("true", record.Attributes["kusto.user.microsoft_internal"]);
    }

    [Fact]
    public void Send_KeepsEventsWhenExportFails()
    {
        _storage.Queue.TryEnqueue(TelemetryTestData.CreateEvent(DateTimeOffset.UtcNow));

        var result = CreateSender(new RecordingExporter(ExportResult.Failure)).Send(background: true, TimeSpan.FromSeconds(30));

        Assert.Equal(TelemetrySendStatus.Failed, result.Status);
        Assert.Single(_storage.Queue.GetPendingFiles());
        Assert.NotNull(_storage.Queue.GetLastSendAttempt());
    }

    [Fact]
    public void Send_DropsExpiredMalformedAndInvalidEvents()
    {
        _storage.Queue.TryEnqueue(TelemetryTestData.CreateEvent(DateTimeOffset.UtcNow.AddHours(-48)));
        var withArguments = TelemetryTestData.CreateEvent(DateTimeOffset.UtcNow);
        withArguments.CommandName = "table list --filter secret";
        _storage.Queue.TryEnqueue(withArguments);
        var futureSchema = TelemetryTestData.CreateEvent(DateTimeOffset.UtcNow);
        futureSchema.SchemaVersion = 2;
        _storage.Queue.TryEnqueue(futureSchema);
        File.WriteAllText(Path.Combine(_storage.Queue.PendingDirectory, "00000000T000000Z-bad.json"), "{");
        _storage.Queue.TryEnqueue(TelemetryTestData.CreateEvent(DateTimeOffset.UtcNow));
        var exporter = new RecordingExporter(ExportResult.Success);

        var result = CreateSender(exporter).Send(background: false, TimeSpan.FromSeconds(30));

        Assert.Equal(new TelemetrySendResult(TelemetrySendStatus.Sent, Sent: 1, Dropped: 4), result);
        Assert.Single(exporter.Records);
        Assert.Empty(_storage.Queue.GetPendingFiles());
    }

    [Fact]
    public void Send_ExitsWhenAnotherSenderHoldsTheLock()
    {
        _storage.Queue.TryEnqueue(TelemetryTestData.CreateEvent(DateTimeOffset.UtcNow));
        using var otherSender = _storage.Queue.TryAcquireSendLock();
        Assert.NotNull(otherSender);
        var exporter = new RecordingExporter(ExportResult.Success);

        Assert.Equal(TelemetrySendStatus.Busy, CreateSender(exporter).Send(background: false, TimeSpan.FromSeconds(30)).Status);
        Assert.Empty(exporter.Records);
        Assert.Single(_storage.Queue.GetPendingFiles());
    }

    [Fact]
    public void Send_RechecksTheIntervalInBackgroundButNotInForeground()
    {
        _storage.Queue.TryEnqueue(TelemetryTestData.CreateEvent(DateTimeOffset.UtcNow));
        _storage.Queue.TouchLastSend();
        var exporter = new RecordingExporter(ExportResult.Success);

        Assert.Equal(TelemetrySendStatus.NotDue, CreateSender(exporter).Send(background: true, TimeSpan.FromSeconds(30)).Status);
        Assert.Empty(exporter.Records);

        Assert.Equal(TelemetrySendStatus.Sent, CreateSender(exporter).Send(background: false, TimeSpan.FromSeconds(30)).Status);
        Assert.Single(exporter.Records);
    }

    [Fact]
    public void Send_PurgesQueuedDataWhenOptedOut()
    {
        _storage.Queue.TryEnqueue(TelemetryTestData.CreateEvent(DateTimeOffset.UtcNow));
        var optedOut = TelemetrySettings.Create(TelemetrySettingsTests.Env((AppIdentity.TelemetryOptOutEnvVar, "1")), ActiveSettings.ConnectionString, null);
        var exporter = new RecordingExporter(ExportResult.Success);

        var result = new TelemetrySender(optedOut, _storage, () => exporter, NullLogger.Instance).Send(background: true, TimeSpan.FromSeconds(30));

        Assert.Equal(TelemetrySendStatus.OptedOut, result.Status);
        Assert.Empty(exporter.Records);
        Assert.False(Directory.Exists(_storage.Queue.PendingDirectory));
    }

    [Fact]
    public void Send_WaitsForSlowExportsInsteadOfTreatingThemAsFailed()
    {
        // ForceFlush can return once a batch has been read (it polls every second), while the export is still running.
        _storage.Queue.TryEnqueue(TelemetryTestData.CreateEvent(DateTimeOffset.UtcNow));
        _storage.Queue.TryEnqueue(TelemetryTestData.CreateEvent(DateTimeOffset.UtcNow));
        var exporter = new SlowExporter(TimeSpan.FromMilliseconds(1500));

        var result = CreateSender(exporter).Send(background: false, TimeSpan.FromSeconds(30));

        Assert.Equal(new TelemetrySendResult(TelemetrySendStatus.Sent, Sent: 2), result);
        Assert.Equal(2, exporter.Exported);
        Assert.Empty(_storage.Queue.GetPendingFiles());
    }

    [Fact]
    public void Send_ReturnsAfterTheDeadlineWhenTheExporterHangs()
    {
        _storage.Queue.TryEnqueue(TelemetryTestData.CreateEvent(DateTimeOffset.UtcNow));
        using var release = new ManualResetEventSlim();
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var result = CreateSender(new BlockingExporter(release)).Send(background: false, TimeSpan.FromMilliseconds(500));

            Assert.Equal(TelemetrySendStatus.TimedOut, result.Status);
            Assert.Single(_storage.Queue.GetPendingFiles());
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(20), $"Send took {stopwatch.Elapsed}.");
        }
        finally
        {
            release.Set();
        }
    }

    private TelemetrySender CreateSender(BaseExporter<LogRecord> exporter)
        => new(ActiveSettings, _storage, () => exporter, NullLogger.Instance);

    private sealed class RecordingExporter(ExportResult result) : BaseExporter<LogRecord>
    {
        public ConcurrentQueue<(DateTime Timestamp, Dictionary<string, object?> Attributes)> Records { get; } = new();

        public override ExportResult Export(in Batch<LogRecord> batch)
        {
            foreach (var record in batch)
            {
                Records.Enqueue((record.Timestamp, record.Attributes!.ToDictionary(a => a.Key, a => a.Value)));
            }

            return result;
        }
    }

    private sealed class BlockingExporter(ManualResetEventSlim release) : BaseExporter<LogRecord>
    {
        public override ExportResult Export(in Batch<LogRecord> batch)
        {
            // Read the batch first like real exporters do, so ForceFlush reports it as consumed.
            foreach (var _ in batch)
            {
            }

            release.Wait(TimeSpan.FromSeconds(30));
            return ExportResult.Failure;
        }
    }

    private sealed class SlowExporter(TimeSpan delay) : BaseExporter<LogRecord>
    {
        private int _exported;

        public int Exported => Volatile.Read(ref _exported);

        public override ExportResult Export(in Batch<LogRecord> batch)
        {
            var count = 0;
            foreach (var _ in batch)
            {
                count++;
            }

            Thread.Sleep(delay);
            Interlocked.Add(ref _exported, count);
            return ExportResult.Success;
        }
    }
}

// Changes process-wide environment variables read by the Azure Monitor exporter and OpenTelemetry.
[Collection("Console")]
public sealed class TelemetryWireTests : IDisposable
{
    private const string ConnectionString = "InstrumentationKey=00000000-0000-0000-0000-000000000001;IngestionEndpoint=https://telemetry.example.test/";
    private readonly TelemetryTestDirectory _directory = new();
    private readonly Dictionary<string, string?> _originalEnvironment = new();

    public TelemetryWireTests()
    {
        foreach (var (name, value) in new[]
        {
            ("APPLICATIONINSIGHTS_STATSBEAT_DISABLED", "true"),
            ("APPLICATIONINSIGHTS_SDKSTATS_DISABLED", "true"),
            ("OTEL_RESOURCE_ATTRIBUTES", "private.resource=synthetic-private-resource"),
            ("OTEL_SERVICE_NAME", "synthetic-private-service")
        })
        {
            _originalEnvironment[name] = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, value);
        }
    }

    public void Dispose()
    {
        foreach (var (name, value) in _originalEnvironment)
        {
            Environment.SetEnvironmentVariable(name, value);
        }

        _directory.Dispose();
    }

    [Fact]
    public void AzureMonitorEnvelope_MapsUserAndSessionAndCarriesOnlyAllowListedData()
    {
        var storage = new TelemetryStorage(_directory.File("telemetry-id"), _directory.File("telemetry"), TimeProvider.System, NullLogger.Instance);
        var queued = TelemetryTestData.CreateEvent(DateTimeOffset.UtcNow.AddMinutes(-30));
        storage.Queue.TryEnqueue(queued);
        var capture = new CaptureHandler(HttpStatusCode.OK);
        using var client = new HttpClient(capture);
        var options = TelemetrySender.CreateExporterOptions(ConnectionString);
        options.Transport = new HttpClientTransport(client);
        var settings = TelemetrySettings.Create(_ => null, ConnectionString, null);

        var result = new TelemetrySender(settings, storage, () => new AzureMonitorLogExporter(options), NullLogger.Instance)
            .Send(background: false, TimeSpan.FromSeconds(30));

        Assert.Equal(TelemetrySendStatus.Sent, result.Status);
        var body = Assert.Single(capture.Bodies);
        using var envelope = JsonDocument.Parse(body.Trim());
        var root = envelope.RootElement;
        var tags = root.GetProperty("tags");
        Assert.Equal(queued.TrackingId.ToString("D"), tags.GetProperty("ai.user.id").GetString());
        Assert.True(IsAbsentOrNull(tags, "ai.user.authUserId"));
        Assert.Equal(queued.SessionId.ToString("D"), tags.GetProperty("ai.session.id").GetString());
        Assert.True(IsAbsentOrNull(tags, "ai.cloud.roleInstance"), tags.ToString());
        Assert.True(IsAbsentOrNull(tags, "ai.cloud.role"), tags.ToString());
        Assert.True(Math.Abs((root.GetProperty("time").GetDateTimeOffset() - queued.Timestamp).TotalMilliseconds) < 1);
        var data = root.GetProperty("data");
        Assert.Equal("EventData", data.GetProperty("baseType").GetString());
        Assert.Equal("cli.command", data.GetProperty("baseData").GetProperty("name").GetString());
        var properties = data.GetProperty("baseData").GetProperty("properties");
        // Mapped attributes become the event name and tags; the exporter adds only the constant logger category.
        Assert.Equal(
            TelemetryTestData.ExportedAttributes
                .Except(["microsoft.custom_event.name", "enduser.pseudo.id", "microsoft.session.id"])
                .Append("CategoryName")
                .Order(StringComparer.Ordinal),
            properties.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(UsageEvents.CategoryName, properties.GetProperty("CategoryName").GetString());
        Assert.Equal("true", properties.GetProperty("kusto.user.microsoft_internal").GetString());
        Assert.Equal(queued.EventId.ToString("D"), properties.GetProperty("event.id").GetString());
        Assert.Equal("table list", properties.GetProperty("command.name").GetString());
        Assert.False(properties.TryGetProperty(TelemetrySender.TimestampAttribute, out _));
        Assert.DoesNotContain(TelemetryAccountClassifier.MicrosoftTenantId, body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("synthetic-private", body, StringComparison.Ordinal);
        Assert.DoesNotContain(TelemetryTestDirectory.Root, body, StringComparison.OrdinalIgnoreCase);
        foreach (var identifying in new[] { Environment.MachineName, Dns.GetHostName(), Environment.UserName })
        {
            if (identifying.Length >= 4)
            {
                Assert.DoesNotContain(identifying, body, StringComparison.OrdinalIgnoreCase);
            }
        }

        Assert.Empty(storage.Queue.GetPendingFiles());
    }

    [Fact]
    public void Send_IgnoresOtelSdkDisabled()
    {
        const string name = "OTEL_SDK_DISABLED";
        _originalEnvironment[name] = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, "true");
        var storage = new TelemetryStorage(_directory.File("telemetry-id"), _directory.File("telemetry"), TimeProvider.System, NullLogger.Instance);
        storage.Queue.TryEnqueue(TelemetryTestData.CreateEvent(DateTimeOffset.UtcNow));
        var capture = new CaptureHandler(HttpStatusCode.OK);
        using var client = new HttpClient(capture);
        var options = TelemetrySender.CreateExporterOptions(ConnectionString);
        options.Transport = new HttpClientTransport(client);
        var settings = TelemetrySettings.Create(_ => null, ConnectionString, null);

        var result = new TelemetrySender(settings, storage, () => new AzureMonitorLogExporter(options), NullLogger.Instance)
            .Send(background: false, TimeSpan.FromSeconds(10));

        Assert.Equal(TelemetrySendStatus.Sent, result.Status);
        Assert.Single(capture.Bodies);
        Assert.Empty(storage.Queue.GetPendingFiles());
    }

    [Fact]
    public void AzureMonitorRejection_KeepsQueuedEvents()
    {
        var storage = new TelemetryStorage(_directory.File("telemetry-id"), _directory.File("telemetry"), TimeProvider.System, NullLogger.Instance);
        storage.Queue.TryEnqueue(TelemetryTestData.CreateEvent(DateTimeOffset.UtcNow));
        using var client = new HttpClient(new CaptureHandler(HttpStatusCode.InternalServerError));
        var options = TelemetrySender.CreateExporterOptions(ConnectionString);
        options.Transport = new HttpClientTransport(client);
        var settings = TelemetrySettings.Create(_ => null, ConnectionString, null);

        var result = new TelemetrySender(settings, storage, () => new AzureMonitorLogExporter(options), NullLogger.Instance)
            .Send(background: false, TimeSpan.FromSeconds(30));

        Assert.Equal(TelemetrySendStatus.Failed, result.Status);
        Assert.Single(storage.Queue.GetPendingFiles());
    }

    [Fact]
    public void DevTelemetry_ExportsRootCommandSpanJoiningTraceParent()
    {
        var capture = new CaptureHandler(HttpStatusCode.OK);
        using var client = new HttpClient(capture);
        var dev = new DevTelemetry(DevTelemetrySignals.Traces, options =>
        {
            options.Protocol = OtlpExportProtocol.HttpProtobuf;
            options.Endpoint = new Uri("http://localhost:4318/v1/traces");
            options.HttpClientFactory = () => client;
        });
        const string traceId = "0af7651916cd43dd8448eb211c80319c";
        var telemetry = new CliTelemetry(
            TelemetrySettings.Create(_ => null, null, null),
            "table list",
            dev,
            new CliTelemetryOptions
            {
                GetEnvironmentVariable = name => name == "TRACEPARENT" ? $"00-{traceId}-b7ad6b7169203331-01" : null
            });
        Assert.Equal(traceId, System.Diagnostics.Activity.Current?.TraceId.ToHexString());
        using (KustoInstrumentation.ActivitySource.StartActivity("kusto schema lookup"))
        {
        }

        telemetry.SetExitCode(0);
        telemetry.Dispose();

        var bodies = string.Join('\n', capture.Bodies);
        Assert.Contains("kusto table list", bodies, StringComparison.Ordinal);
        Assert.Contains("kusto schema lookup", bodies, StringComparison.Ordinal);
    }

    [Fact]
    public void DevTelemetryResource_HasNoGeneratedInstanceIdSoRunsShareOneSource()
    {
        var attributes = DevTelemetry.CreateResource().Build().Attributes.ToDictionary(a => a.Key, a => a.Value);

        Assert.Equal("synthetic-private-service", attributes["service.name"]);
        Assert.DoesNotContain("service.instance.id", attributes.Keys);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DevTelemetry_ExportsQueryTextAndHttpBodiesOnlyThroughOtlp(bool verboseLocalLogs)
    {
        var capture = new CaptureHandler(HttpStatusCode.OK);
        using var otlpClient = new HttpClient(capture);
        var dev = new DevTelemetry(DevTelemetrySignals.Traces | DevTelemetrySignals.Logs, options =>
        {
            options.Protocol = OtlpExportProtocol.HttpProtobuf;
            options.Endpoint = new Uri("http://localhost:4318/v1/otlp");
            options.HttpClientFactory = () => otlpClient;
        });
        var logFile = _directory.File("kusto.log");
        var stderr = new StringWriter();
        // Bodies are exported at the default level and never reach the file or stderr, even at --log-level trace.
        var loggerFactory = LoggingFactoryBuilder.Create(verboseLocalLogs ? LogLevel.Trace : null, logFile, stderr, dev.ConfigureLogging);
        using var kustoClient = new HttpClient(new KustoStubHandler(
            """[{"FrameType":"DataTable","TableName":"PrimaryResult","TableKind":"PrimaryResult","Columns":[{"ColumnName":"v","ColumnType":"string"}],"Rows":[["response-body-marker"]]},{"FrameType":"DataSetCompletion","HasErrors":false}]"""));
        var service = new KustoHttpService(
            kustoClient,
            new FixedTokenProvider("bearer-token-marker"),
            loggerFactory.CreateLogger<KustoHttpService>(),
            loggerFactory.CreateLogger(HttpBodyLog.CategoryName));

        await service.ExecuteQueryAsync(new ResolvedCluster(null, "https://help.kusto.windows.net"), "Samples", "print query_text_marker = 1", false, CancellationToken.None);
        loggerFactory.Dispose();
        dev.Dispose();

        var exported = string.Join('\n', capture.Bodies);
        Assert.Contains("db.query.text", exported, StringComparison.Ordinal);
        Assert.Contains("kusto.http.request.body", exported, StringComparison.Ordinal);
        Assert.Contains("query_text_marker", exported, StringComparison.Ordinal);
        Assert.Contains("kusto.http.response.body", exported, StringComparison.Ordinal);
        Assert.Contains("response-body-marker", exported, StringComparison.Ordinal);
        Assert.DoesNotContain("bearer-token-marker", exported, StringComparison.Ordinal);
        var fileLog = File.Exists(logFile) ? File.ReadAllText(logFile) : "";
        foreach (var local in new[] { fileLog, stderr.ToString() })
        {
            Assert.DoesNotContain(HttpBodyLog.CategoryName, local, StringComparison.Ordinal);
            Assert.DoesNotContain("query_text_marker", local, StringComparison.Ordinal);
            Assert.DoesNotContain("response-body-marker", local, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void HttpBodyLog_CapsLongBodies()
    {
        var capture = new AttributeCaptureProvider();
        using var loggerFactory = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(capture));
        var body = new string('x', HttpBodyLog.MaxBodyLength + 10);

        HttpBodyLog.Response(loggerFactory.CreateLogger(HttpBodyLog.CategoryName), HttpMethod.Post, new Uri("https://help.kusto.windows.net/v2/rest/query"), 200, body);

        var attributes = Assert.Single(capture.Entries);
        Assert.Equal(HttpBodyLog.MaxBodyLength, Assert.IsType<string>(attributes["kusto.http.response.body"]).Length);
        Assert.Equal(body.Length, attributes["kusto.http.body.length"]);
        Assert.Equal(true, attributes["kusto.http.body.truncated"]);
    }

    private sealed class AttributeCaptureProvider : ILoggerProvider, ILogger
    {
        public List<Dictionary<string, object?>> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (state is IReadOnlyList<KeyValuePair<string, object?>> values)
            {
                Entries.Add(values.ToDictionary(pair => pair.Key, pair => pair.Value));
            }
        }

        public void Dispose()
        {
        }
    }

    private sealed class FixedTokenProvider(string token) : ITokenProvider
    {
        public Task<string> GetTokenAsync(ResolvedCluster cluster, CancellationToken cancellationToken) => Task.FromResult(token);
    }

    private sealed class KustoStubHandler(string responseJson) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(responseJson, Encoding.UTF8, "application/json") });
    }

    private static bool IsAbsentOrNull(JsonElement element, string name)
        => !element.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null;

    private sealed class CaptureHandler(HttpStatusCode statusCode) : HttpMessageHandler
    {
        public ConcurrentQueue<string> Bodies { get; } = new();

        // The OTLP and Azure Monitor exporters send synchronously.
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
            => SendAsync(request, cancellationToken).GetAwaiter().GetResult();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var bytes = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            if (bytes.Length > 2 && bytes[0] == 0x1f && bytes[1] == 0x8b)
            {
                using var gzip = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress);
                using var decompressed = new MemoryStream();
                await gzip.CopyToAsync(decompressed, cancellationToken);
                bytes = decompressed.ToArray();
            }

            Bodies.Enqueue(Encoding.UTF8.GetString(bytes));
            return new HttpResponseMessage(statusCode)
            {
                Content = new StringContent("""{"itemsReceived":1,"itemsAccepted":1,"errors":[]}""", Encoding.UTF8, "application/json")
            };
        }
    }
}

internal static class TelemetryTestData
{
    public static readonly string[] QueueFileProperties =
    [
        "schemaVersion", "eventId", "timestamp", "trackingId", "sessionId", "appVersion", "appChannel", "osType",
        "osVersion", "osArchitecture", "processArchitecture", "commandName", "commandOutcome", "agentName",
        "microsoftInternal"
    ];

    public static readonly string[] ExportedAttributes =
    [
        "agent.name", "app.channel", "app.version", "command.name", "command.outcome", "enduser.pseudo.id", "event.id",
        "kusto.user.microsoft_internal", "microsoft.custom_event.name", "microsoft.session.id", "os.architecture",
        "os.type", "os.version", "process.architecture", "schema.version"
    ];

    public static QueuedUsageEvent CreateEvent(DateTimeOffset timestamp)
        => new()
        {
            SchemaVersion = QueuedUsageEvent.CurrentSchemaVersion,
            EventId = Guid.NewGuid(),
            Timestamp = timestamp,
            TrackingId = Guid.NewGuid(),
            SessionId = Guid.NewGuid(),
            AppVersion = "1.2.3-pre.1",
            AppChannel = "prerelease",
            OsType = "windows",
            OsVersion = "10.0.26100.0",
            OsArchitecture = "x64",
            ProcessArchitecture = "x64",
            CommandName = "table list",
            CommandOutcome = CommandOutcomes.Success,
            AgentName = "copilot-cli, copilot-app",
            MicrosoftInternal = true
        };

    public static QueuedUsageEvent ReadSingle(TelemetryQueue queue)
        => JsonSerializer.Deserialize(
            File.ReadAllText(Assert.Single(queue.GetPendingFiles())),
            KustoJsonSerializerContext.Default.QueuedUsageEvent)!;
}

internal sealed class MutableTimeProvider(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;

    public override DateTimeOffset GetUtcNow() => Now;
}

internal sealed class TelemetryTestDirectory : IDisposable
{
    public static readonly string Root = Path.Combine(TestIsolation.Root, "telemetry-tests");

    private readonly string _path = Path.Combine(Root, Guid.NewGuid().ToString("N"));

    public TelemetryTestDirectory() => Directory.CreateDirectory(_path);

    public string File(string name) => Path.Combine(_path, name);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
