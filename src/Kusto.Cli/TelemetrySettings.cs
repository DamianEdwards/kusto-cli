using System.Reflection;

namespace Kusto.Cli;

/// <summary>Which developer telemetry signals are exported live via OTLP.</summary>
[Flags]
internal enum DevTelemetrySignals
{
    None = 0,
    Traces = 1,
    Metrics = 2,
    Logs = 4
}

/// <summary>
/// Telemetry configuration resolved from build-time assembly metadata and environment variables.
/// Usage telemetry needs a connection string embedded at build time and is disabled by
/// <c>KUSTO_CLI_TELEMETRY_OPT_OUT</c> or <c>DO_NOT_TRACK</c>. Developer telemetry is independent of
/// the opt-out and is enabled per signal by the standard <c>OTEL_EXPORTER_OTLP_*ENDPOINT</c> variables.
/// </summary>
internal sealed class TelemetrySettings
{
    public const int DefaultSendIntervalMinutes = 60;
    internal const int MinimumBuildSendIntervalMinutes = 5;
    internal const string ConnectionStringMetadataKey = "ApplicationInsightsConnectionString";
    internal const string SendIntervalMetadataKey = "TelemetrySendIntervalMinutes";

    public string? ConnectionString { get; init; }

    /// <summary>The minimum time between background sends of queued usage events.</summary>
    public TimeSpan SendInterval { get; init; } = TimeSpan.FromMinutes(DefaultSendIntervalMinutes);

    /// <summary>True when <see cref="SendInterval"/> comes from <c>KUSTO_CLI_TELEMETRY_SEND_INTERVAL_MINUTES</c>.</summary>
    public bool SendIntervalOverridden { get; init; }

    /// <summary>The environment variable that opted out of usage telemetry, if any.</summary>
    public string? OptOutVariable { get; init; }

    public DevTelemetrySignals DevSignals { get; init; }

    public bool IsOptedOut => OptOutVariable is not null;

    public bool IsTrackingConfigured => !string.IsNullOrWhiteSpace(ConnectionString);

    public bool IsTrackingActive => IsTrackingConfigured && !IsOptedOut;

    public static TelemetrySettings FromEnvironment()
        => Create(
            Environment.GetEnvironmentVariable,
            ReadAssemblyMetadata(ConnectionStringMetadataKey),
            ReadAssemblyMetadata(SendIntervalMetadataKey));

    internal static TelemetrySettings Create(
        Func<string, string?> getEnvironmentVariable,
        string? connectionString,
        string? buildSendIntervalMinutes)
    {
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);

        var intervalMinutes = int.TryParse(buildSendIntervalMinutes, out var buildMinutes) && buildMinutes >= MinimumBuildSendIntervalMinutes
            ? buildMinutes
            : DefaultSendIntervalMinutes;
        var overridden = false;
        if (int.TryParse(getEnvironmentVariable(AppIdentity.TelemetrySendIntervalEnvVar)?.Trim(), out var overrideMinutes))
        {
            // Clamped so a bad value can't start a sender on every command.
            intervalMinutes = Math.Max(1, overrideMinutes);
            overridden = true;
        }

        return new TelemetrySettings
        {
            ConnectionString = string.IsNullOrWhiteSpace(connectionString) ? null : connectionString.Trim(),
            SendInterval = TimeSpan.FromMinutes(intervalMinutes),
            SendIntervalOverridden = overridden,
            OptOutVariable = GetOptOutVariable(getEnvironmentVariable),
            DevSignals = GetDevSignals(getEnvironmentVariable)
        };
    }

    internal static string? GetOptOutVariable(Func<string, string?> getEnvironmentVariable)
    {
        foreach (var name in (ReadOnlySpan<string>)[AppIdentity.TelemetryOptOutEnvVar, AppIdentity.DoNotTrackEnvVar])
        {
            if (IsTruthy(getEnvironmentVariable(name)))
            {
                return name;
            }
        }

        return null;
    }

    internal static bool IsTruthy(string? value)
        => value?.Trim().ToLowerInvariant() is "1" or "true" or "yes" or "on";

    internal static DevTelemetrySignals GetDevSignals(Func<string, string?> getEnvironmentVariable)
    {
        if (string.Equals(getEnvironmentVariable("OTEL_SDK_DISABLED")?.Trim(), "true", StringComparison.OrdinalIgnoreCase))
        {
            return DevTelemetrySignals.None;
        }

        var hasSharedEndpoint = !string.IsNullOrWhiteSpace(getEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT"));
        var signals = DevTelemetrySignals.None;
        if (IsSignalEnabled(getEnvironmentVariable, hasSharedEndpoint, "TRACES"))
        {
            signals |= DevTelemetrySignals.Traces;
        }

        if (IsSignalEnabled(getEnvironmentVariable, hasSharedEndpoint, "METRICS"))
        {
            signals |= DevTelemetrySignals.Metrics;
        }

        if (IsSignalEnabled(getEnvironmentVariable, hasSharedEndpoint, "LOGS"))
        {
            signals |= DevTelemetrySignals.Logs;
        }

        return signals;
    }

    private static bool IsSignalEnabled(Func<string, string?> getEnvironmentVariable, bool hasSharedEndpoint, string signal)
        => (hasSharedEndpoint || !string.IsNullOrWhiteSpace(getEnvironmentVariable($"OTEL_EXPORTER_OTLP_{signal}_ENDPOINT")))
            && !string.Equals(getEnvironmentVariable($"OTEL_{signal}_EXPORTER")?.Trim(), "none", StringComparison.OrdinalIgnoreCase);

    private static string? ReadAssemblyMetadata(string key)
        => typeof(TelemetrySettings).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == key)?.Value;
}
