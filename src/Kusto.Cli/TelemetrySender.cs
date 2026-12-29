using System.Diagnostics;
using Azure.Monitor.OpenTelemetry.Exporter;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Resources;

namespace Kusto.Cli;

internal enum TelemetrySendStatus
{
    NotConfigured,
    OptedOut,
    Busy,
    NotDue,
    NothingToSend,
    Sent,
    Failed,
    TimedOut
}

internal sealed record TelemetrySendResult(TelemetrySendStatus Status, int Sent = 0, int Dropped = 0, int Remaining = 0);

/// <summary>
/// Forwards queued usage events to Application Insights. Runs as <c>kusto _telemetry send</c>, normally started in
/// the background by a command at most once per send interval. Only one sender runs at a time (an exclusive lock
/// file), the attempt is recorded before any network call, and events are deleted only after their batch is
/// accepted. Events are replayed through <see cref="ILogger"/> into a dedicated OpenTelemetry pipeline with the
/// Azure Monitor log exporter, restoring each event's original timestamp; one POST carries up to 512 events.
/// </summary>
internal sealed class TelemetrySender(
    TelemetrySettings settings,
    TelemetryStorage storage,
    Func<BaseExporter<LogRecord>> createExporter,
    ILogger logger)
{
    public static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    internal const string CustomEventName = "cli.command";
    internal const int ChunkSize = 500;
    internal const string TimestampAttribute = "kusto.replay.timestamp";

    public TelemetrySendResult Send(bool background, TimeSpan deadline)
    {
        if (!settings.IsTrackingActive)
        {
            storage.PurgeTrackedData();
            return new TelemetrySendResult(settings.IsOptedOut ? TelemetrySendStatus.OptedOut : TelemetrySendStatus.NotConfigured);
        }

        using var activity = KustoInstrumentation.ActivitySource.StartActivity("kusto telemetry send");
        var result = SendCore(background, deadline);
        activity?.SetTag("kusto.telemetry.status", result.Status.ToString());
        activity?.SetTag("kusto.telemetry.sent", result.Sent);
        activity?.SetTag("kusto.telemetry.dropped", result.Dropped);
        activity?.SetTag("kusto.telemetry.remaining", result.Remaining);
        if (result.Status is TelemetrySendStatus.Failed or TelemetrySendStatus.TimedOut)
        {
            activity?.SetStatus(ActivityStatusCode.Error);
        }

        return result;
    }

    private TelemetrySendResult SendCore(bool background, TimeSpan deadline)
    {
        var stopwatch = Stopwatch.StartNew();
        using var sendLock = storage.Queue.TryAcquireSendLock();
        if (sendLock is null)
        {
            return new TelemetrySendResult(TelemetrySendStatus.Busy);
        }

        if (background && !storage.Queue.IsSendDue(settings.SendInterval))
        {
            return new TelemetrySendResult(TelemetrySendStatus.NotDue);
        }

        var pending = storage.Queue.ReadPending(TelemetryQueue.MaxPendingEvents, out var dropped);
        if (pending.Count == 0)
        {
            return new TelemetrySendResult(TelemetrySendStatus.NothingToSend, Dropped: dropped);
        }

        // Record the attempt before contacting the network so failures are throttled too.
        if (!storage.Queue.TouchLastSend() && background)
        {
            return new TelemetrySendResult(TelemetrySendStatus.Failed, Dropped: dropped, Remaining: pending.Count);
        }

        var status = TelemetrySendStatus.Sent;
        var sent = 0;
        var exporter = new ExportResultTracker(createExporter());
        var batchProcessor = new BatchLogRecordExportProcessor(
            exporter,
            maxQueueSize: 2048,
            scheduledDelayMilliseconds: 60_000,
            exporterTimeoutMilliseconds: (int)deadline.TotalMilliseconds,
            maxExportBatchSize: 512);
        using (var loggerFactory = CreateLoggerFactory(batchProcessor))
        {
            var replayLogger = loggerFactory.CreateLogger(UsageEvents.CategoryName);
            foreach (var chunk in pending.Chunk(ChunkSize))
            {
                var remaining = deadline - stopwatch.Elapsed;
                if (remaining <= TimeSpan.Zero)
                {
                    status = TelemetrySendStatus.TimedOut;
                    break;
                }

                exporter.Reset();
                foreach (var item in chunk)
                {
                    replayLogger.Log(LogLevel.Information, default, CreateAttributes(item.Event), null, static (_, _) => string.Empty);
                }

                // ForceFlush only starts the export: it can return once the batch has been read, while the POST is
                // still in flight. The result is known only when the exporter returns for every record.
                batchProcessor.ForceFlush((int)Math.Ceiling(remaining.TotalMilliseconds));
                if (!exporter.WaitForExports(chunk.Length, deadline - stopwatch.Elapsed, out var succeeded))
                {
                    status = TelemetrySendStatus.TimedOut;
                    break;
                }

                if (!succeeded)
                {
                    status = TelemetrySendStatus.Failed;
                    break;
                }

                storage.Queue.Delete(chunk);
                sent += chunk.Length;
            }
        }

        logger.LogDebug(
            "Usage telemetry send finished: {Status}, {Sent} sent, {Dropped} dropped, {Remaining} remaining.",
            status, sent, dropped, pending.Count - sent);
        return new TelemetrySendResult(status, sent, dropped, pending.Count - sent);
    }

    internal static Func<BaseExporter<LogRecord>> CreateAzureMonitorExporterFactory(string connectionString)
        => () =>
        {
            // Exporter self-diagnostics aren't part of the usage data contract, and SDK stats probe Azure VM metadata.
            Environment.SetEnvironmentVariable("APPLICATIONINSIGHTS_STATSBEAT_DISABLED", "true");
            Environment.SetEnvironmentVariable("APPLICATIONINSIGHTS_SDKSTATS_DISABLED", "true");
            return new AzureMonitorLogExporter(CreateExporterOptions(connectionString));
        };

    internal static AzureMonitorExporterOptions CreateExporterOptions(string connectionString)
        => new()
        {
            ConnectionString = connectionString,
            DisableOfflineStorage = true,
            EnableLiveMetrics = false,
            EnableStandardMetrics = false,
            EnablePerformanceCounters = false,
            EnableTraceBasedLogsSampler = false,
            Retry = { MaxRetries = 0, NetworkTimeout = TimeSpan.FromSeconds(10) }
        };

    private static ILoggerFactory CreateLoggerFactory(BatchLogRecordExportProcessor batchProcessor)
        => LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Information);
            // OpenTelemetry reads environment variables unless a configuration is registered. An empty one keeps
            // OTEL_SDK_DISABLED, which is for developer telemetry only, from disabling this pipeline.
            builder.Services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
            builder.AddOpenTelemetry(options =>
            {
                // Never import OTEL_RESOURCE_ATTRIBUTES or resource detectors into usage data.
                options.SetResourceBuilder(ResourceBuilder.CreateEmpty());
                options.IncludeScopes = false;
                options.IncludeFormattedMessage = false;
                options.AddProcessor(new ReplayProcessor());
                options.AddProcessor(batchProcessor);
            });
        });

    /// <summary>
    /// Maps a queued event to exporter attributes. <c>microsoft.custom_event.name</c> makes it an Application
    /// Insights custom event, <c>enduser.pseudo.id</c> becomes <c>user_Id</c>, and <c>microsoft.session.id</c>
    /// becomes <c>session_Id</c>. Everything else becomes a custom dimension.
    /// </summary>
    internal static List<KeyValuePair<string, object?>> CreateAttributes(QueuedUsageEvent usageEvent)
    {
        List<KeyValuePair<string, object?>> attributes =
        [
            new("microsoft.custom_event.name", CustomEventName),
            new("enduser.pseudo.id", usageEvent.TrackingId.ToString("D")),
            new("microsoft.session.id", usageEvent.SessionId.ToString("D")),
            new("event.id", usageEvent.EventId.ToString("D")),
            new("schema.version", usageEvent.SchemaVersion.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new("app.version", usageEvent.AppVersion),
            new("app.channel", usageEvent.AppChannel),
            new("os.type", usageEvent.OsType),
            new("os.version", usageEvent.OsVersion),
            new("os.architecture", usageEvent.OsArchitecture),
            new("process.architecture", usageEvent.ProcessArchitecture),
            new("command.name", usageEvent.CommandName),
            new("command.outcome", usageEvent.CommandOutcome),
            new("agent.name", usageEvent.AgentName),
            new(TimestampAttribute, usageEvent.Timestamp)
        ];
        if (usageEvent.MicrosoftInternal is { } microsoftInternal)
        {
            attributes.Add(new("kusto.user.microsoft_internal", microsoftInternal ? "true" : "false"));
        }

        return attributes;
    }

    /// <summary>Restores each event's queued timestamp and removes trace correlation before export.</summary>
    private sealed class ReplayProcessor : BaseProcessor<LogRecord>
    {
        public override void OnEnd(LogRecord data)
        {
            data.TraceId = default;
            data.SpanId = default;
            data.TraceFlags = default;
            if (data.Attributes is not { } attributes)
            {
                return;
            }

            var filtered = new List<KeyValuePair<string, object?>>(attributes.Count);
            foreach (var attribute in attributes)
            {
                if (attribute.Key == TimestampAttribute)
                {
                    if (attribute.Value is DateTimeOffset timestamp)
                    {
                        data.Timestamp = timestamp.UtcDateTime;
                    }

                    continue;
                }

                filtered.Add(attribute);
            }

            data.Attributes = filtered;
        }
    }

    /// <summary>Tracks how many records the inner exporter has finished exporting since the last <see cref="Reset"/>.</summary>
    private sealed class ExportResultTracker(BaseExporter<LogRecord> inner) : BaseExporter<LogRecord>
    {
        // A monitor (not System.Threading.Lock) so senders can wait for export completion with Monitor.Wait.
        private readonly object _gate = new();
        private long _exported;
        private bool _failed;

        public void Reset()
        {
            lock (_gate)
            {
                _exported = 0;
                _failed = false;
            }
        }

        /// <summary>
        /// Waits until <paramref name="count"/> records have been exported or an export has failed. Returns false
        /// on timeout; otherwise <paramref name="succeeded"/> reports whether every export succeeded.
        /// </summary>
        public bool WaitForExports(long count, TimeSpan timeout, out bool succeeded)
        {
            var stopwatch = Stopwatch.StartNew();
            lock (_gate)
            {
                while (!_failed && _exported < count)
                {
                    var remaining = timeout - stopwatch.Elapsed;
                    if (remaining <= TimeSpan.Zero)
                    {
                        succeeded = false;
                        return false;
                    }

                    Monitor.Wait(_gate, remaining);
                }

                succeeded = !_failed;
                return true;
            }
        }

        public override ExportResult Export(in Batch<LogRecord> batch)
        {
            var count = batch.Count;
            ExportResult result;
            try
            {
                result = inner.Export(batch);
            }
            catch (Exception)
            {
                result = ExportResult.Failure;
            }

            lock (_gate)
            {
                _exported += count;
                _failed |= result != ExportResult.Success;
                Monitor.PulseAll(_gate);
            }

            return result;
        }

        protected override bool OnForceFlush(int timeoutMilliseconds) => inner.ForceFlush(timeoutMilliseconds);

        protected override bool OnShutdown(int timeoutMilliseconds) => inner.Shutdown(timeoutMilliseconds);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
