using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Kusto.Cli;

/// <summary>
/// Developer telemetry: exports the CLI's traces, metrics, and logs live via OTLP to an endpoint the user
/// configures with the standard <c>OTEL_EXPORTER_OTLP_*</c> environment variables. Only the enabled signals get
/// a provider. This is independent of usage telemetry and its opt-out.
/// </summary>
internal sealed class DevTelemetry : IDisposable
{
    internal const string ServiceName = "kusto-cli";

    private readonly ResourceBuilder _resource;
    private readonly Action<OtlpExporterOptions>? _configureExporter;
    private readonly TracerProvider? _tracerProvider;
    private readonly MeterProvider? _meterProvider;

    public DevTelemetry(DevTelemetrySignals signals, Action<OtlpExporterOptions>? configureExporter = null)
    {
        Signals = signals;
        _configureExporter = configureExporter;
        _resource = CreateResource();
        if (signals.HasFlag(DevTelemetrySignals.Traces))
        {
            // Azure SDK (Azure.Identity, Azure.Core) spans are opt-in through this switch.
            AppContext.SetSwitch("Azure.Experimental.EnableActivitySource", true);
            _tracerProvider = Sdk.CreateTracerProviderBuilder()
                .SetResourceBuilder(_resource)
                .AddSource(KustoInstrumentation.Name, "System.Net.Http", "Azure.*")
                .AddOtlpExporter(ConfigureExporter)
                .Build();
        }

        if (signals.HasFlag(DevTelemetrySignals.Metrics))
        {
            _meterProvider = Sdk.CreateMeterProviderBuilder()
                .SetResourceBuilder(_resource)
                .AddMeter(KustoInstrumentation.Name, "System.Net.Http", "System.Runtime")
                .AddOtlpExporter(ConfigureExporter)
                .Build();
        }
    }

    public DevTelemetrySignals Signals { get; }

    /// <summary>Adds the OTLP logging provider to a logger factory when the logs signal is enabled.</summary>
    public void ConfigureLogging(ILoggingBuilder builder)
    {
        if (!Signals.HasFlag(DevTelemetrySignals.Logs))
        {
            return;
        }

        builder.AddOpenTelemetry(options =>
        {
            options.SetResourceBuilder(_resource);
            options.IncludeScopes = true;
            options.IncludeFormattedMessage = true;
            options.AddOtlpExporter(ConfigureExporter);
        });

        // Request/response bodies are exported regardless of --log-level; no other logger receives them.
        builder.AddFilter<OpenTelemetryLoggerProvider>(HttpBodyLog.CategoryName, HttpBodyLog.Level);
    }

    /// <summary>
    /// <c>service.name</c> defaults to <c>kusto-cli</c>; <c>OTEL_SERVICE_NAME</c> and <c>OTEL_RESOURCE_ATTRIBUTES</c>
    /// override it because the environment detector is added last. No <c>service.instance.id</c> is generated, so
    /// every run reports as the same service instead of a new instance per process; set one through
    /// <c>OTEL_RESOURCE_ATTRIBUTES</c> to tell sources apart.
    /// </summary>
    internal static ResourceBuilder CreateResource()
        => ResourceBuilder.CreateEmpty()
            .AddService(ServiceName, serviceVersion: TelemetryEnvironment.AppVersion, autoGenerateServiceInstanceId: false)
            .AddTelemetrySdk()
            .AddEnvironmentVariableDetector();

    public void Dispose()
    {
        // Disposing flushes buffered spans and collects metrics one last time.
        _tracerProvider?.Dispose();
        _meterProvider?.Dispose();
    }

    private void ConfigureExporter(OtlpExporterOptions options) => _configureExporter?.Invoke(options);
}
