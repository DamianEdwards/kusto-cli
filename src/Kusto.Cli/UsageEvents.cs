using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Kusto.Cli;

/// <summary>
/// The usage event logged once per tracked command. It's an ordinary <see cref="ILogger"/> entry: dev
/// telemetry exports it live (when OTLP logging is enabled), and <see cref="UsageQueueLoggerProvider"/> queues
/// it for usage telemetry when that's armed. Only the command path and outcome category are logged.
/// </summary>
internal static partial class UsageEvents
{
    public const string CategoryName = "Kusto.Cli.Usage";
    internal const string CommandNameKey = "CommandName";
    internal const string CommandOutcomeKey = "CommandOutcome";

    [LoggerMessage(EventId = 1, EventName = "CommandCompleted", Level = LogLevel.Information,
        Message = "Command '{CommandName}' completed with outcome {CommandOutcome}.")]
    public static partial void CommandCompleted(ILogger logger, string commandName, string commandOutcome);
}

/// <summary>
/// Captures <see cref="UsageEvents.CategoryName"/> entries and hands the command path and outcome to the usage
/// recorder. Every other category, and every other state value, is ignored. Its filter rules are registered
/// with it so capture doesn't depend on <c>--log-level</c>.
/// </summary>
internal sealed class UsageQueueLoggerProvider(Action<string, string> record) : ILoggerProvider
{
    public static void Register(ILoggingBuilder builder, Action<string, string> record)
    {
        builder.AddProvider(new UsageQueueLoggerProvider(record));
        builder.AddFilter<UsageQueueLoggerProvider>(null, LogLevel.None);
        builder.AddFilter<UsageQueueLoggerProvider>(UsageEvents.CategoryName, LogLevel.Information);
    }

    public ILogger CreateLogger(string categoryName)
        => string.Equals(categoryName, UsageEvents.CategoryName, StringComparison.Ordinal)
            ? new UsageLogger(record)
            : NullLogger.Instance;

    public void Dispose()
    {
    }

    private sealed class UsageLogger(Action<string, string> record) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel is >= LogLevel.Information and < LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel) || state is not IReadOnlyList<KeyValuePair<string, object?>> values)
            {
                return;
            }

            string? commandName = null;
            string? commandOutcome = null;
            foreach (var (key, value) in values)
            {
                if (key == UsageEvents.CommandNameKey)
                {
                    commandName = value as string;
                }
                else if (key == UsageEvents.CommandOutcomeKey)
                {
                    commandOutcome = value as string;
                }
            }

            if (commandName is not null && commandOutcome is not null)
            {
                record(commandName, commandOutcome);
            }
        }
    }
}

/// <summary>Builds and queues usage events, stamping the allow-listed environment fields at write time.</summary>
internal sealed class TrackedUsageRecorder(
    TelemetryStorage storage,
    Guid trackingId,
    string agentName,
    ILogger logger)
{
    public bool Recorded { get; private set; }

    public void Record(string commandName, string commandOutcome)
    {
        try
        {
            var usageEvent = new QueuedUsageEvent
            {
                SchemaVersion = QueuedUsageEvent.CurrentSchemaVersion,
                EventId = Guid.NewGuid(),
                Timestamp = storage.Clock.GetUtcNow(),
                TrackingId = trackingId,
                SessionId = storage.Session.Touch(),
                AppVersion = TelemetryEnvironment.AppVersion,
                AppChannel = TelemetryEnvironment.AppChannel,
                OsType = TelemetryEnvironment.OsType,
                OsVersion = TelemetryEnvironment.OsVersion,
                OsArchitecture = TelemetryEnvironment.OsArchitecture,
                ProcessArchitecture = TelemetryEnvironment.ProcessArchitecture,
                CommandName = commandName,
                CommandOutcome = commandOutcome,
                AgentName = agentName,
                MicrosoftInternal = storage.Classifier.Read()
            };
            if (storage.Queue.TryEnqueue(usageEvent))
            {
                Recorded = true;
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not record the usage event.");
        }
    }
}

/// <summary>The machine and build fields recorded with each usage event.</summary>
internal static class TelemetryEnvironment
{
    public static string AppVersion { get; } = GetAppVersion();

    public static string AppChannel { get; } = GetChannel(AppVersion);

    public static string OsType { get; } =
        OperatingSystem.IsWindows() ? "windows"
        : OperatingSystem.IsLinux() ? "linux"
        : OperatingSystem.IsMacOS() ? "macos"
        : "other";

    public static string OsVersion { get; } = Environment.OSVersion.Version.ToString();

    public static string OsArchitecture { get; } = RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();

    public static string ProcessArchitecture { get; } = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();

    public static string GetAgentName(Func<string, string?> getEnvironmentVariable)
        => AgentEnvironment.Detect(getEnvironmentVariable)?.Name ?? "none";

    internal static string GetChannel(string version)
    {
        if (!VersionHelper.TryParse(version, out var parsed))
        {
            return "unknown";
        }

        return VersionHelper.IsDevBuild(parsed) ? "dev"
            : VersionHelper.IsPreReleaseBuild(parsed) ? "prerelease"
            : "stable";
    }

    private static string GetAppVersion()
    {
        var informationalVersion = typeof(TelemetryEnvironment).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrWhiteSpace(informationalVersion))
        {
            return "unknown";
        }

        var metadataIndex = informationalVersion.IndexOf('+');
        return metadataIndex >= 0 ? informationalVersion[..metadataIndex] : informationalVersion;
    }
}
