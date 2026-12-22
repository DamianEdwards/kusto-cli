using System.CommandLine;
using System.Globalization;
using Microsoft.Extensions.Logging;

namespace Kusto.Cli;

/// <summary>
/// Hidden <c>kusto _telemetry</c> commands. <c>send --background</c> is started by tracked commands when a send is
/// due; <c>send</c> and <c>status</c> let maintainers verify usage telemetry. These commands are never tracked.
/// </summary>
internal static class TelemetryCommands
{
    public static Command Create()
    {
        var command = new Command("_telemetry", "Usage telemetry maintenance.")
        {
            Hidden = true
        };

        var backgroundOption = new Option<bool>("--background")
        {
            Hidden = true
        };
        var send = new Command("send", "Send queued usage events now, ignoring the send interval.")
        {
            Hidden = true
        };
        send.Options.Add(backgroundOption);
        send.SetAction(parseResult => RunSend(parseResult.GetValue(backgroundOption)));

        var status = new Command("status", "Show usage and developer telemetry status.")
        {
            Hidden = true
        };
        status.SetAction(_ => RunStatus());

        command.Subcommands.Add(send);
        command.Subcommands.Add(status);
        return command;
    }

    private static int RunSend(bool background)
    {
        var deadline = TelemetrySender.Deadline;
        // A hung exporter must never leave a sender running: the OS releases the send lock when the process exits.
        using var watchdog = new Timer(
            static state => Environment.Exit((int)state!),
            background ? 0 : 1,
            deadline + TimeSpan.FromSeconds(10),
            Timeout.InfiniteTimeSpan);
        using var loggerFactory = LoggingFactoryBuilder.Create(null, configure: CliTelemetry.Current.ConfigureLogging);
        var logger = loggerFactory.CreateLogger("Kusto.Cli.Telemetry");
        try
        {
            var settings = TelemetrySettings.FromEnvironment();
            var sender = new TelemetrySender(
                settings,
                TelemetryStorage.CreateDefault(logger),
                TelemetrySender.CreateAzureMonitorExporterFactory(settings.ConnectionString ?? string.Empty),
                logger);
            var result = sender.Send(background, deadline);
            if (background)
            {
                return 0;
            }

            var (message, exitCode) = Describe(result, settings);
            (exitCode == 0 ? Console.Out : Console.Error).WriteLine(message);
            return exitCode;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Usage telemetry send failed.");
            if (!background)
            {
                ConsoleOutput.WriteError(ErrorMapper.Map(ex));
            }

            return background ? 0 : 1;
        }
    }

    internal static (string Message, int ExitCode) Describe(TelemetrySendResult result, TelemetrySettings settings)
    {
        var dropped = result.Dropped > 0 ? $" Dropped {result.Dropped} expired or invalid event(s)." : string.Empty;
        return result.Status switch
        {
            TelemetrySendStatus.NotConfigured => ("kusto: This build doesn't include a usage telemetry connection string, so nothing is sent.", 1),
            TelemetrySendStatus.OptedOut => ($"Usage telemetry is turned off by {settings.OptOutVariable}; queued usage data was deleted.", 0),
            TelemetrySendStatus.Busy => ("kusto: Another usage telemetry send is in progress.", 1),
            TelemetrySendStatus.NotDue => ("A usage telemetry send isn't due yet.", 0),
            TelemetrySendStatus.NothingToSend => ("No usage events are queued." + dropped, 0),
            TelemetrySendStatus.Sent => ($"Sent {result.Sent} usage event(s).{dropped}", 0),
            TelemetrySendStatus.TimedOut => ($"kusto: Sending usage events timed out; {result.Sent} sent and {result.Remaining} kept for the next send.{dropped}", 1),
            _ => ($"kusto: Sending usage events failed; {result.Sent} sent and {result.Remaining} kept for the next send.{dropped}", 1)
        };
    }

    private static int RunStatus()
    {
        var settings = TelemetrySettings.FromEnvironment();
        using var loggerFactory = LoggingFactoryBuilder.Create(null);
        var storage = TelemetryStorage.CreateDefault(loggerFactory.CreateLogger("Kusto.Cli.Telemetry"));
        Console.Out.WriteLine(new OutputFormatter().Format(
            new CliOutput { Properties = GetStatus(settings, storage) },
            OutputFormat.Human));
        return 0;
    }

    internal static Dictionary<string, string?> GetStatus(TelemetrySettings settings, TelemetryStorage storage)
    {
        var interval = (int)settings.SendInterval.TotalMinutes;
        var lastSend = storage.Queue.GetLastSendAttempt();
        var classification = storage.Classifier.Read();
        return new Dictionary<string, string?>
        {
            ["Usage telemetry"] = settings.IsOptedOut
                ? $"off ({settings.OptOutVariable} is set)"
                : settings.IsTrackingConfigured ? "on" : "off (not configured in this build)",
            ["Connection string"] = settings.IsTrackingConfigured ? "embedded" : "not embedded",
            ["Send interval"] = $"{interval} minute{(interval == 1 ? string.Empty : "s")} ({(settings.SendIntervalOverridden ? AppIdentity.TelemetrySendIntervalEnvVar : "build setting")})",
            ["Tracking ID"] = storage.Ids.TryRead()?.ToString("D") ?? "not created yet",
            ["Tracking ID file"] = storage.Ids.Path,
            ["Queued events"] = storage.Queue.GetPendingFiles().Count.ToString(CultureInfo.InvariantCulture),
            ["Last send attempt"] = lastSend?.ToString("u", CultureInfo.InvariantCulture) ?? "never",
            ["Microsoft corporate account"] = classification switch
            {
                true => "yes",
                false => "no",
                null => "unknown"
            },
            ["Developer telemetry"] = settings.DevSignals == DevTelemetrySignals.None
                ? "off"
                : settings.DevSignals.ToString().ToLowerInvariant()
        };
    }
}
