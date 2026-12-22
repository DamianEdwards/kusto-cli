namespace Kusto.Cli.Tests;

// Runs in the non-parallel "Console" collection so tests that temporarily change these
// environment variables can never interleave with it.
[Collection("Console")]
public sealed class TestIsolationTests
{
    [Fact]
    public void DefaultPaths_ResolveUnderIsolatedTestRoot()
    {
        var resolver = new SchemaCacheSettingsResolver();

        AssertIsolated(AppPaths.GetAppHomeDirectory());
        AssertIsolated(AppPaths.GetNotesPath());
        AssertIsolated(AppPaths.GetHintStatePath());
        AssertIsolated(AppPaths.GetUpdateStatePath());
        AssertIsolated(AppPaths.GetUpdateLockPath());
        AssertIsolated(AppPaths.GetUpdateCheckPath());
        AssertIsolated(AppPaths.GetTelemetryIdPath());
        AssertIsolated(AppPaths.GetTelemetryDirectory());
        AssertIsolated(FileConfigStore.ResolveConfigPath());
        AssertIsolated(FileConfigStore.ResolveConfigDirectory(null));
        AssertIsolated(resolver.ResolveCacheDirectory(new KustoConfig()));
        AssertIsolated(resolver.ResolveCacheDirectory(new KustoConfig { SchemaCache = new SchemaCacheConfig { Enabled = false } }));
    }

    [Fact]
    public void TestSchemaCacheResolver_DefaultDirectoryIsUnderIsolatedTestRoot()
    {
        var resolver = TestIsolation.CreateSchemaCacheResolver();

        AssertIsolated(resolver.ResolveDefaultCacheDirectoryPath());
        AssertIsolated(resolver.ResolveCacheDirectory(new KustoConfig { SchemaCache = new SchemaCacheConfig { Enabled = false } }));
    }

    private static void AssertIsolated(string path)
    {
        var root = Path.GetFullPath(TestIsolation.Root) + Path.DirectorySeparatorChar;
        Assert.StartsWith(root, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase);
    }
}
