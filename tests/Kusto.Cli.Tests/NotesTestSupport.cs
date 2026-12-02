using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;

namespace Kusto.Cli.Tests;

internal static class NotesTestSupport
{
    public static FileNotesStore CreateStore(
        string notesPath,
        SchemaCacheSettingsResolver? resolver = null,
        TextWriter? standardError = null,
        TimeSpan? lockTimeout = null)
    {
        var legacyStore = new OfflineTableDataStore(resolver ?? TestIsolation.CreateSchemaCacheResolver(), NullLogger<OfflineTableDataStore>.Instance);
        return new FileNotesStore(
            notesPath,
            legacyStore,
            standardError ?? TextWriter.Null,
            NullLogger<FileNotesStore>.Instance,
            lockTimeout: lockTimeout);
    }

    /// <summary>
    /// Writes a schema cache entry the way earlier versions did, including legacy table notes.
    /// </summary>
    public static async Task WriteLegacyCacheEntryAsync(string cacheDirectory, DatabaseSchemaCacheEntry entry)
    {
        Directory.CreateDirectory(cacheDirectory);
        await using var stream = File.Create(GetCachePath(cacheDirectory, entry.ClusterUrl, entry.DatabaseName));
        await JsonSerializer.SerializeAsync(stream, entry, KustoJsonSerializerContext.Default.DatabaseSchemaCacheEntry);
    }

    public static string GetCachePath(string cacheDirectory, string clusterUrl, string database)
    {
        var keyBytes = Encoding.UTF8.GetBytes($"database-schema:v1:{clusterUrl.ToLowerInvariant()}|{database.ToLowerInvariant()}");
        var hash = Convert.ToHexString(SHA256.HashData(keyBytes)).ToLowerInvariant();
        return Path.Combine(cacheDirectory, $"{hash}.json");
    }

    public static string CreateSchemaJson(string database, params string[] tableNames)
    {
        var tables = string.Join(",", tableNames.Select(table =>
            $$"""
            "{{table}}": { "Name": "{{table}}", "OrderedColumns": [{"Name":"State","Type":"System.String"}] }
            """));
        return $$"""
            { "Databases": { "{{database}}": { "Name": "{{database}}", "Tables": { {{tables}} }, "MajorVersion": 1, "MinorVersion": 1 } } }
            """;
    }

    public static string CreateTemporaryDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"kusto-notes-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    public static void DeleteDirectory(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }
}
