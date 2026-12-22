using System.CommandLine;
using System.CommandLine.Parsing;
using System.Diagnostics;
using Azure.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Kusto.Cli;

internal sealed class CliTelemetryOptions
{
    public Func<ILogger, TelemetryStorage> CreateStorage { get; init; } = TelemetryStorage.CreateDefault;

    public Func<string, string?> GetEnvironmentVariable { get; init; } = Environment.GetEnvironmentVariable;

    public TextWriter? StandardError { get; init; }

    public Func<bool> UseAnsi { get; init; } = ConsoleRendering.ShouldUseAnsiForStandardError;

    public Action<ILogger, string[]> LaunchBackground { get; init; } =
        static (logger, arguments) => BackgroundProcessLauncher.TryStart(logger, "background telemetry send", arguments);
}

/// <summary>
/// Process-level owner of telemetry, created in <c>Program.cs</c> and reached through <see cref="Current"/>
/// (a no-op instance unless set, so tests and direct <see cref="CliRunner"/> callers are unaffected).
/// <list type="bullet">
/// <item>Developer telemetry: starts the OTLP providers and a root <c>kusto &lt;command&gt;</c> span when enabled.</item>
/// <item>Usage telemetry: for tracked commands, shows the first-run notice or arms the on-disk queue, then logs one
/// usage event on completion and starts the background sender when a send is due. Commands never send inline.</item>
/// </list>
/// Its surface exposes no OpenTelemetry types; command code only sees <see cref="ILogger"/>-based hooks.
/// </summary>
internal sealed class CliTelemetry : IDisposable
{
    internal static readonly string[] SendArguments = ["_telemetry", "send", "--background"];

    private static readonly AsyncLocal<CliTelemetry?> s_current = new();

    private readonly TelemetrySettings _settings;
    private readonly CliTelemetryOptions _options;
    private readonly DevTelemetry? _dev;
    private readonly Activity? _rootActivity;
    private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
    private readonly DeferredLogger _logger = new();
    private TelemetryStorage? _storage;
    private TrackedUsageRecorder? _recorder;
    private bool _begun;
    private bool _completed;

    internal CliTelemetry(TelemetrySettings settings, string? commandName, DevTelemetry? dev, CliTelemetryOptions options)
    {
        _settings = settings;
        CommandName = commandName;
        _dev = dev;
        _options = options;
        if (dev?.Signals.HasFlag(DevTelemetrySignals.Traces) == true)
        {
            _rootActivity = StartRootActivity(commandName, options.GetEnvironmentVariable);
        }
    }

    public static CliTelemetry Current
    {
        get => s_current.Value ?? Disabled;
        set => s_current.Value = value;
    }

    internal static CliTelemetry Disabled { get; } = new(new TelemetrySettings(), null, null, new CliTelemetryOptions());

    /// <summary>The canonical command path (for example <c>table list</c>), or null when parsing failed.</summary>
    public string? CommandName { get; }

    internal bool IsTrackingArmed => _recorder is not null;

    public static CliTelemetry Start(ParseResult parseResult)
    {
        try
        {
            var settings = TelemetrySettings.FromEnvironment();
            DevTelemetry? dev = null;
            if (settings.DevSignals != DevTelemetrySignals.None)
            {
                try
                {
                    dev = new DevTelemetry(settings.DevSignals);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // Invalid OTLP settings must never break the CLI.
                    dev = null;
                }
            }

            return new CliTelemetry(settings, GetCommandName(parseResult), dev, new CliTelemetryOptions());
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return Disabled;
        }
    }

    /// <summary>
    /// The canonical command path from command names only (never aliases, arguments, or option values), or null
    /// for parse errors and the root command.
    /// </summary>
    internal static string? GetCommandName(ParseResult parseResult)
    {
        if (parseResult.Errors.Count > 0)
        {
            return null;
        }

        var names = new List<string>();
        for (SymbolResult? result = parseResult.CommandResult; result is not null; result = result.Parent)
        {
            if (result is CommandResult { Command: not RootCommand } commandResult)
            {
                names.Add(commandResult.Command.Name);
            }
        }

        names.Reverse();
        return names.Count > 0 ? string.Join(' ', names) : null;
    }

    /// <summary>
    /// Called when a tracked command starts. The first tracked command in a profile only shows the notice;
    /// later ones arm the usage queue. Opted-out runs delete any queued usage data.
    /// </summary>
    public void BeginTrackedCommand()
    {
        if (_begun || CommandName is null || !_settings.IsTrackingConfigured)
        {
            return;
        }

        _begun = true;
        try
        {
            var storage = _options.CreateStorage(_logger);
            if (_settings.IsOptedOut)
            {
                storage.PurgeTrackedData();
                return;
            }

            switch (storage.Ids.GetOrCreate())
            {
                case { Origin: TelemetryIdOrigin.Existing } id:
                    _storage = storage;
                    _recorder = new TrackedUsageRecorder(
                        storage,
                        id.Value,
                        TelemetryEnvironment.GetAgentName(_options.GetEnvironmentVariable),
                        _logger);
                    break;
                case { Origin: TelemetryIdOrigin.Created }:
                    var standardError = _options.StandardError ?? Console.Error;
                    standardError.WriteLine(ConsoleStyle.ColorizeWarning(CreateNotice(_settings.SendInterval), _options.UseAnsi()));
                    break;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Could not start usage telemetry.");
        }
    }

    /// <summary>Lets telemetry internals log through the command's logger factory.</summary>
    public void UseLogger(ILoggerFactory loggerFactory)
        => _logger.Target = loggerFactory.CreateLogger("Kusto.Cli.Telemetry");

    /// <summary>
    /// Adds telemetry logging providers to a command's logger factory: OTLP logs when developer logging is enabled,
    /// and the usage queue when usage telemetry is armed.
    /// </summary>
    public void ConfigureLogging(ILoggingBuilder builder)
    {
        _dev?.ConfigureLogging(builder);
        if (_recorder is { } recorder)
        {
            UsageQueueLoggerProvider.Register(builder, recorder.Record);
        }
    }

    public ITokenProvider WrapTokenProvider(ITokenProvider tokenProvider)
        => _recorder is not null && _storage is { } storage
            ? new ClassifyingTokenProvider(tokenProvider, storage.Classifier)
            : tokenProvider;

    public TokenCredential WrapCredential(TokenCredential credential)
        => _recorder is not null && _storage is { } storage
            ? new ClassifyingTokenCredential(credential, storage.Classifier)
            : credential;

    /// <summary>
    /// Logs the usage event for a finished tracked command and, when usage events are queued and a send is due,
    /// starts <c>kusto _telemetry send --background</c> without waiting for it.
    /// </summary>
    public void CommandCompleted(ILoggerFactory loggerFactory, string outcome, bool allowBackgroundSend = true)
    {
        if (CommandName is null || _completed)
        {
            return;
        }

        _completed = true;
        _rootActivity?.SetTag("command.outcome", outcome);
        try
        {
            UsageEvents.CommandCompleted(loggerFactory.CreateLogger(UsageEvents.CategoryName), CommandName, outcome);
            KustoInstrumentation.CommandDuration.Record(
                _stopwatch.Elapsed.TotalSeconds,
                new KeyValuePair<string, object?>("command.name", CommandName),
                new KeyValuePair<string, object?>("command.outcome", outcome));
            if (allowBackgroundSend
                && _recorder is { Recorded: true }
                && _storage is { } storage
                && storage.Queue.IsSendDue(_settings.SendInterval))
            {
                _options.LaunchBackground(_logger, SendArguments);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Could not record usage telemetry.");
        }
    }

    public void SetExitCode(int exitCode)
    {
        if (_rootActivity is null)
        {
            return;
        }

        _rootActivity.SetTag("process.exit.code", exitCode);
        if (exitCode != 0)
        {
            _rootActivity.SetStatus(ActivityStatusCode.Error);
        }
    }

    internal static string CreateNotice(TimeSpan sendInterval)
    {
        var minutes = (int)sendInterval.TotalMinutes;
        var frequency = minutes switch
        {
            60 => "once an hour",
            1 => "once a minute",
            _ when minutes % 60 == 0 => $"once every {minutes / 60} hours",
            _ => $"once every {minutes} minutes"
        };
        return string.Join(
            Environment.NewLine,
            "kusto: Telemetry",
            "  The Kusto CLI collects basic usage data to help improve it: the command name (never its arguments,",
            "  queries, results, or cluster/database names), whether it succeeded, the CLI version, OS and",
            "  architecture, a detected AI agent name, whether you sign in with a Microsoft corporate account,",
            "  and random install and session IDs stored in your Kusto profile. Data is queued locally and sent in",
            $"  the background at most {frequency}. Nothing is recorded for this first run.",
            $"  To opt out, set {AppIdentity.TelemetryOptOutEnvVar}=1 ({AppIdentity.DoNotTrackEnvVar}=1 also works).",
            $"  Privacy policy: {AppIdentity.PrivacyPolicyUrl}");
    }

    public void Dispose()
    {
        if (ReferenceEquals(this, Disabled))
        {
            return;
        }

        _rootActivity?.Dispose();
        _dev?.Dispose();
    }

    private static Activity? StartRootActivity(string? commandName, Func<string, string?> getEnvironmentVariable)
    {
        // Join the caller's trace when it passes W3C trace context through the environment.
        var parent = default(ActivityContext);
        var traceParent = getEnvironmentVariable("TRACEPARENT");
        if (!string.IsNullOrWhiteSpace(traceParent))
        {
            ActivityContext.TryParse(traceParent, getEnvironmentVariable("TRACESTATE"), isRemote: true, out parent);
        }

        var activity = KustoInstrumentation.ActivitySource.StartActivity(
            commandName is null ? AppIdentity.CommandName : $"{AppIdentity.CommandName} {commandName}",
            ActivityKind.Internal,
            parent);
        activity?.SetTag("command.name", commandName);
        return activity;
    }

    private sealed class DeferredLogger : ILogger
    {
        public ILogger Target { get; set; } = NullLogger.Instance;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => Target.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => Target.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            try
            {
                Target.Log(logLevel, eventId, state, exception, formatter);
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }
}
