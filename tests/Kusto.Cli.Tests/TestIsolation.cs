using System.Runtime.CompilerServices;

namespace Kusto.Cli.Tests;

/// <summary>
/// Points every path the CLI resolves from the environment (app home, config, notes, schema cache,
/// hint state, update state, telemetry) at a per-process temp directory before any test runs, so the test
/// suite can never read, migrate, or overwrite a contributor's real saved state. It also opts out of
/// usage telemetry and clears OpenTelemetry endpoints and trace context inherited from the test host.
/// </summary>
/// <remarks>
/// Tests that change these variables must save and restore them and run in the non-parallel
/// "Console" collection, so they never race with tests relying on the isolated values.
/// </remarks>
internal static class TestIsolation
{
    public static readonly string Root = Path.Combine(
        Path.GetTempPath(),
        "kusto-tests-isolated",
        $"{Environment.ProcessId}-{Guid.NewGuid():N}");

    public static string HomeDirectory => Path.Combine(Root, "home");

    public static string SchemaCacheDirectory => Path.Combine(Root, "schema-cache");

    public static readonly IReadOnlyDictionary<string, string> Variables = new Dictionary<string, string>
    {
        [AppIdentity.HomeEnvVar] = HomeDirectory,
        ["KUSTO_CONFIG_PATH"] = Path.Combine(HomeDirectory, "config.json"),
        [AppPaths.NotesPathEnvVar] = Path.Combine(HomeDirectory, "notes.json"),
        [SchemaCacheSettingsResolver.CachePathEnvironmentVariable] = SchemaCacheDirectory,
        ["XDG_CACHE_HOME"] = Path.Combine(Root, "xdg-cache"),
        // Usage telemetry stays off; telemetry tests inject their own settings and environment.
        [AppIdentity.TelemetryOptOutEnvVar] = "1",
    };

    /// <summary>Variables cleared so the test host's OpenTelemetry or trace context never leaks into tests.</summary>
    public static readonly IReadOnlyList<string> ClearedVariables =
    [
        "OTEL_EXPORTER_OTLP_ENDPOINT",
        "OTEL_EXPORTER_OTLP_TRACES_ENDPOINT",
        "OTEL_EXPORTER_OTLP_METRICS_ENDPOINT",
        "OTEL_EXPORTER_OTLP_LOGS_ENDPOINT",
        "TRACEPARENT",
        "TRACESTATE",
        AppIdentity.TelemetrySendIntervalEnvVar,
    ];

    [ModuleInitializer]
    internal static void Initialize()
    {
        Directory.CreateDirectory(HomeDirectory);
        foreach (var (name, value) in Variables)
        {
            Environment.SetEnvironmentVariable(name, value);
        }

        foreach (var name in ClearedVariables)
        {
            Environment.SetEnvironmentVariable(name, null);
        }

        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        };
    }

    /// <summary>
    /// A schema cache resolver that ignores environment overrides and resolves the platform default
    /// directory under the isolated root, for tests that rely on <c>schemaCache.path</c> from config.
    /// </summary>
    public static SchemaCacheSettingsResolver CreateSchemaCacheResolver()
        => new(
            _ => null,
            _ => Path.Combine(Root, "local-app-data"),
            () => Path.Combine(Root, "user-home"));
}
