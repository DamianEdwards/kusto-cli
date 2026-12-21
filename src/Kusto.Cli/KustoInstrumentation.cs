using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Kusto.Cli;

/// <summary>
/// The CLI's own <see cref="ActivitySource"/> and <see cref="Meter"/>. Command and service code instruments
/// itself only with these BCL types (plus <c>ILogger</c>); OpenTelemetry is wired up in the composition root and
/// exports them only when developer telemetry is enabled. Never record query text, tokens, or response bodies.
/// </summary>
internal static class KustoInstrumentation
{
    public const string Name = "Kusto.Cli";

    public static readonly ActivitySource ActivitySource = new(Name, TelemetryEnvironment.AppVersion);

    public static readonly Meter Meter = new(Name, TelemetryEnvironment.AppVersion);

    public static readonly Histogram<double> CommandDuration = Meter.CreateHistogram<double>(
        "kusto.cli.command.duration", unit: "s", description: "Duration of kusto commands.");

    public static readonly Histogram<double> RequestDuration = Meter.CreateHistogram<double>(
        "kusto.cli.request.duration", unit: "s", description: "Duration of requests to Kusto clusters.");

    public static readonly Histogram<double> TokenDuration = Meter.CreateHistogram<double>(
        "kusto.cli.auth.token.duration", unit: "s", description: "Time to acquire an access token for a cluster.");

    public static readonly Counter<long> SchemaCacheLookups = Meter.CreateCounter<long>(
        "kusto.cli.schema_cache.lookups", unit: "{lookup}", description: "Table schema lookups by cache result.");
}
