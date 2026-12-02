using System.Runtime.CompilerServices;

namespace Kusto.Cli.Tests;

/// <summary>
/// Points every path the CLI resolves from the environment (app home, config, notes, schema cache,
/// hint state, update state) at a per-process temp directory before any test runs, so the test
/// suite can never read, migrate, or overwrite a contributor's real saved state.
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
    };

    [ModuleInitializer]
    internal static void Initialize()
    {
        Directory.CreateDirectory(HomeDirectory);
        foreach (var (name, value) in Variables)
        {
            Environment.SetEnvironmentVariable(name, value);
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
