using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;

namespace Kusto.Cli.Tests;

public sealed class TableOfflineDataManagerTests : IDisposable
{
    private const string ClusterUrl = "https://help.kusto.windows.net";
    private const string Database = "Samples";

    private readonly string _root = NotesTestSupport.CreateTemporaryDirectory();

    public void Dispose() => NotesTestSupport.DeleteDirectory(_root);

    [Fact]
    public async Task AddTableNoteAsync_ThenShowTableNotesAsync_ReturnsSequentialIds()
    {
        var (manager, _, config) = CreateEnvironment("a");

        _ = await manager.AddTableNoteAsync(config, ClusterUrl, Database, "StormEvents", "First note", CancellationToken.None);
        _ = await manager.AddTableNoteAsync(config, ClusterUrl, Database, "StormEvents", "Second note", CancellationToken.None);

        var output = await manager.ShowTableNotesAsync(config, ClusterUrl, Database, "StormEvents", null, CancellationToken.None);

        Assert.NotNull(output.Table);
        Assert.Equal(["Id", "Note"], output.Table.Columns);
        Assert.Equal(2, output.Table.Rows.Count);
        Assert.Equal("1", output.Table.Rows[0][0]);
        Assert.Equal("First note", output.Table.Rows[0][1]);
        Assert.Equal("2", output.Table.Rows[1][0]);
        Assert.Equal("Second note", output.Table.Rows[1][1]);
    }

    [Fact]
    public async Task TableNotes_AreStoredInNotesStoreNotSchemaCache()
    {
        var (manager, notesStore, config) = CreateEnvironment("a");

        _ = await manager.AddTableNoteAsync(config, ClusterUrl, Database, "StormEvents", "Remember this", CancellationToken.None);

        var document = await notesStore.ReadAsync(config, CancellationToken.None);
        var note = Assert.Single(document.GetNotes(NoteScope.ForTable(ClusterUrl, Database, "StormEvents")));
        Assert.Equal("Remember this", note.Text);
        Assert.NotNull(note.CreatedAtUtc);
        Assert.Empty(Directory.GetFiles(CacheDirectory("a")));

        _ = await manager.DeleteTableNoteAsync(config, ClusterUrl, Database, "StormEvents", 1, CancellationToken.None);
        Assert.Equal(0, (await notesStore.ReadAsync(config, CancellationToken.None)).CountNotes());
    }

    [Fact]
    public async Task ClearOfflineDataAsync_WhenSpecificTableCleared_RemovesEntryAndKeepsNotes()
    {
        var (manager, notesStore, config) = CreateEnvironment("a");
        await CreateStore().WriteEntryAsync(config, CreateSchemaEntry(Database, "StormEvents"), CancellationToken.None);
        _ = await manager.AddTableNoteAsync(config, ClusterUrl, Database, "StormEvents", "Remember this table", CancellationToken.None);

        var output = await manager.ClearOfflineDataAsync(config, ClusterUrl, Database, "StormEvents", CancellationToken.None);
        var entry = await CreateStore().TryReadEntryAsync(config, ClusterUrl, Database, CancellationToken.None);

        Assert.StartsWith("Cleared offline data for table 'StormEvents'.", output.Message, StringComparison.Ordinal);
        Assert.Contains("Saved notes for table 'StormEvents' were kept", output.Message, StringComparison.Ordinal);
        Assert.Null(entry);
        Assert.Single((await notesStore.ReadAsync(config, CancellationToken.None)).GetNotes(NoteScope.ForTable(ClusterUrl, Database, "StormEvents")));
    }

    [Fact]
    public async Task ClearOfflineDataAsync_WhenAllCleared_KeepsNotes()
    {
        var (manager, notesStore, config) = CreateEnvironment("a");
        await CreateStore().WriteEntryAsync(config, CreateSchemaEntry(Database, "StormEvents"), CancellationToken.None);
        _ = await manager.AddTableNoteAsync(config, ClusterUrl, Database, "StormEvents", "Keep me", CancellationToken.None);

        var output = await manager.ClearOfflineDataAsync(config, null, null, null, CancellationToken.None);

        Assert.Equal(
            "Cleared offline data for 1 tables across 1 databases. Saved notes were kept; use 'kusto notes clear' or 'kusto notes purge' to remove them.",
            output.Message);
        Assert.Empty(Directory.GetFiles(CacheDirectory("a")));
        Assert.Equal(1, (await notesStore.ReadAsync(config, CancellationToken.None)).CountNotes());
    }

    [Fact]
    public async Task ClearOfflineDataAsync_MigratesLegacyNotesBeforeDeletingCacheEntries()
    {
        var (manager, notesStore, config) = CreateEnvironment("a");
        var legacyEntry = CreateSchemaEntry(Database, "StormEvents");
        legacyEntry.TableNotes = new Dictionary<string, List<string>> { ["StormEvents"] = ["Legacy note"] };
        await NotesTestSupport.WriteLegacyCacheEntryAsync(CacheDirectory("a"), legacyEntry);

        _ = await manager.ClearOfflineDataAsync(config, null, null, null, CancellationToken.None);

        var note = Assert.Single((await notesStore.ReadAsync(config, CancellationToken.None)).GetNotes(NoteScope.ForTable(ClusterUrl, Database, "StormEvents")));
        Assert.Equal("Legacy note", note.Text);
    }

    [Fact]
    public async Task ExportOfflineDataAsync_AndImportOfflineDataAsync_RoundTripsEntriesAndNotes()
    {
        var exportPath = Path.Combine(_root, "export.json");
        var (sourceManager, _, sourceConfig) = CreateEnvironment("source");
        await CreateStore().WriteEntryAsync(sourceConfig, CreateSchemaEntry(Database, "StormEvents"), CancellationToken.None);
        _ = await sourceManager.AddTableNoteAsync(sourceConfig, ClusterUrl, Database, "StormEvents", "Exported note", CancellationToken.None);

        var exportOutput = await sourceManager.ExportOfflineDataAsync(sourceConfig, exportPath, CancellationToken.None);

        var exported = JsonSerializer.Deserialize(await File.ReadAllTextAsync(exportPath), KustoJsonSerializerContext.Default.OfflineTableDataExport)!;
        Assert.Equal(2, exported.FormatVersion);
        Assert.Null(Assert.Single(exported.Entries).TableNotes);
        Assert.Equal(1, exported.Notes!.CountNotes());

        var (targetManager, targetNotesStore, targetConfig) = CreateEnvironment("target");
        var importOutput = await targetManager.ImportOfflineDataAsync(targetConfig, exportPath, CancellationToken.None);
        var importedEntry = await CreateStore().TryReadEntryAsync(targetConfig, ClusterUrl, Database, CancellationToken.None);
        var importedNotes = await targetNotesStore.ReadAsync(targetConfig, CancellationToken.None);

        Assert.Contains("Exported 1 offline data entries and 1 notes", exportOutput.Message, StringComparison.Ordinal);
        Assert.Contains("Imported 1 offline data entries and 1 notes", importOutput.Message, StringComparison.Ordinal);
        Assert.NotNull(importedEntry);
        Assert.Equal("v1.1", importedEntry.SchemaVersion);
        Assert.Equal("Exported note", Assert.Single(importedNotes.GetNotes(NoteScope.ForTable(ClusterUrl, Database, "StormEvents"))).Text);

        // Re-importing does not duplicate notes.
        var reimportOutput = await targetManager.ImportOfflineDataAsync(targetConfig, exportPath, CancellationToken.None);
        Assert.Contains("and 0 notes", reimportOutput.Message, StringComparison.Ordinal);
        Assert.Equal(1, (await targetNotesStore.ReadAsync(targetConfig, CancellationToken.None)).CountNotes());
    }

    [Fact]
    public async Task ImportOfflineDataAsync_AcceptsVersion1FilesAndRoutesNotesToNotesStore()
    {
        var importPath = Path.Combine(_root, "v1.json");
        var schemaEntry = CreateSchemaEntry(Database, "StormEvents");
        schemaEntry.TableNotes = new Dictionary<string, List<string>> { ["StormEvents"] = ["Schema note"] };
        var payload = new OfflineTableDataExport
        {
            FormatVersion = 1,
            Entries =
            [
                schemaEntry,
                new DatabaseSchemaCacheEntry
                {
                    ClusterUrl = "https://HELP.kusto.windows.net/",
                    DatabaseName = "NotesOnly",
                    TableNotes = new Dictionary<string, List<string>> { ["Logs"] = ["Only a note", " "] }
                }
            ]
        };
        await File.WriteAllTextAsync(importPath, JsonSerializer.Serialize(payload, KustoJsonSerializerContext.Default.OfflineTableDataExport));
        var (manager, notesStore, config) = CreateEnvironment("a");

        var output = await manager.ImportOfflineDataAsync(config, importPath, CancellationToken.None);

        var notes = await notesStore.ReadAsync(config, CancellationToken.None);
        Assert.Contains("Imported 1 offline data entries and 2 notes", output.Message, StringComparison.Ordinal);
        Assert.Equal("Schema note", Assert.Single(notes.GetNotes(NoteScope.ForTable(ClusterUrl, Database, "StormEvents"))).Text);
        Assert.Equal("Only a note", Assert.Single(notes.GetNotes(NoteScope.ForTable(ClusterUrl, "NotesOnly", "Logs"))).Text);
        Assert.Single(Directory.GetFiles(CacheDirectory("a")));
        var cachedEntry = await CreateStore().TryReadEntryAsync(config, ClusterUrl, Database, CancellationToken.None);
        Assert.Empty(cachedEntry!.TableNotes!);
    }

    [Fact]
    public async Task PurgeOfflineDataAsync_RemovesMissingTablesAndKeepsNotes()
    {
        var (manager, notesStore, config) = CreateEnvironment("a", command =>
        {
            Assert.Equal(".show tables | project TableName", command);
            return new TabularData(["TableName"], [["OtherTable"]]);
        });
        await CreateStore().WriteEntryAsync(config, CreateSchemaEntry(Database, "StormEvents", "OtherTable"), CancellationToken.None);
        _ = await manager.AddTableNoteAsync(config, ClusterUrl, Database, "StormEvents", "Stale table note", CancellationToken.None);

        var output = await manager.PurgeOfflineDataAsync(config, CancellationToken.None);
        var entry = await CreateStore().TryReadEntryAsync(config, ClusterUrl, Database, CancellationToken.None);

        Assert.Equal(
            "Purged offline data for 1 tables across 1 databases. Saved notes were kept; use 'kusto notes clear' or 'kusto notes purge' to remove them.",
            output.Message);
        Assert.NotNull(entry);
        Assert.Equal(["OtherTable"], DatabaseSchemaJson.GetTableNames(entry.SchemaJson, Database));
        Assert.Single((await notesStore.ReadAsync(config, CancellationToken.None)).GetNotes(NoteScope.ForTable(ClusterUrl, Database, "StormEvents")));
    }

    [Fact]
    public async Task PurgeOfflineDataAsync_SkipsUnrecognizedClusters()
    {
        var (manager, _, config) = CreateEnvironment("a", _ => throw new InvalidOperationException("Must not contact the cluster."));
        var entry = CreateSchemaEntry(Database, "StormEvents");
        entry.ClusterUrl = "https://attacker.example.com";
        await CreateStore().WriteEntryAsync(config, entry, CancellationToken.None);

        var output = await manager.PurgeOfflineDataAsync(config, CancellationToken.None);

        Assert.Contains("Skipped 'https://attacker.example.com': not a saved cluster or a known Kusto host.", output.Message, StringComparison.Ordinal);
        Assert.NotNull(await CreateStore().TryReadEntryAsync(config, "https://attacker.example.com", Database, CancellationToken.None));
    }

    [Fact]
    public async Task ImportOfflineDataAsync_RejectsNonHttpsClusterUrls()
    {
        var (manager, _, config) = CreateEnvironment("a");
        var file = Path.Combine(_root, "http-offline.json");
        await File.WriteAllTextAsync(file, """
            { "formatVersion": 2, "entries": [{ "clusterUrl": "http://attacker.example.com", "databaseName": "db", "schemaJson": "{}" }] }
            """);

        var error = await Assert.ThrowsAsync<UserFacingException>(() => manager.ImportOfflineDataAsync(config, file, CancellationToken.None));

        Assert.Contains("doesn't use https", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("clear-all")]
    [InlineData("clear-table")]
    [InlineData("purge")]
    [InlineData("import")]
    public async Task OfflineDataChanges_WhenLegacyNotesCannotBeMigrated_FailAndKeepNotes(string operation)
    {
        var (manager, _, config) = CreateEnvironment("ro", _ => new TabularData(["TableName"], [["OtherTable"]]));
        var entry = CreateSchemaEntry(Database, "StormEvents", "OtherTable");
        entry.TableNotes = new Dictionary<string, List<string>> { ["StormEvents"] = ["Legacy note"] };
        await NotesTestSupport.WriteLegacyCacheEntryAsync(CacheDirectory("ro"), entry);
        // A file where the notes folder should be makes the notes location unwritable.
        await File.WriteAllTextAsync(Path.Combine(_root, "ro", "home"), "not a directory");
        var importFile = Path.Combine(_root, "import.json");
        await File.WriteAllTextAsync(importFile, $$"""
            { "formatVersion": 2, "entries": [{ "clusterUrl": "{{ClusterUrl}}", "databaseName": "{{Database}}", "schemaJson": {{JsonSerializer.Serialize(NotesTestSupport.CreateSchemaJson(Database, "OtherTable"))}} }] }
            """);

        Task<CliOutput> action = operation switch
        {
            "clear-all" => manager.ClearOfflineDataAsync(config, null, null, null, CancellationToken.None),
            "clear-table" => manager.ClearOfflineDataAsync(config, ClusterUrl, Database, "StormEvents", CancellationToken.None),
            "purge" => manager.PurgeOfflineDataAsync(config, CancellationToken.None),
            _ => manager.ImportOfflineDataAsync(config, importFile, CancellationToken.None)
        };
        await Assert.ThrowsAsync<UserFacingException>(() => action);

        var cached = await CreateStore().TryReadEntryAsync(config, ClusterUrl, Database, CancellationToken.None);
        Assert.NotNull(cached);
        Assert.Equal(["Legacy note"], cached.TableNotes!["StormEvents"]);
    }

    [Fact]
    public async Task WriteEntryAsync_WithoutMigrationAssertion_KeepsLegacyNotesOnDisk()
    {
        var (_, _, config) = CreateEnvironment("keep");
        var entry = CreateSchemaEntry(Database, "StormEvents");
        entry.TableNotes = new Dictionary<string, List<string>> { ["StormEvents"] = ["Legacy note"] };
        await NotesTestSupport.WriteLegacyCacheEntryAsync(CacheDirectory("keep"), entry);

        await CreateStore().WriteEntryAsync(config, CreateSchemaEntry(Database, "StormEvents", "New"), CancellationToken.None);
        var kept = await CreateStore().TryReadEntryAsync(config, ClusterUrl, Database, CancellationToken.None);
        await CreateStore().WriteEntryAsync(config, CreateSchemaEntry(Database, "StormEvents"), CancellationToken.None, legacyNotesMigrated: true);
        var dropped = await CreateStore().TryReadEntryAsync(config, ClusterUrl, Database, CancellationToken.None);

        Assert.Equal(["Legacy note"], kept!.TableNotes!["StormEvents"]);
        Assert.Contains("New", DatabaseSchemaJson.GetTableNames(kept.SchemaJson, Database));
        Assert.Empty(dropped!.TableNotes!);
    }

    [Fact]
    public async Task ClearOfflineDataAsync_AfterSwitchingCacheDirectory_MigratesTheNewDirectoryFirst()
    {
        var (manager, notesStore, config) = CreateEnvironment("multi");
        var first = CreateSchemaEntry(Database, "StormEvents");
        first.TableNotes = new Dictionary<string, List<string>> { ["StormEvents"] = ["First directory note"] };
        await NotesTestSupport.WriteLegacyCacheEntryAsync(CacheDirectory("multi"), first);
        _ = await notesStore.ReadAsync(config, CancellationToken.None);

        var secondDirectory = Path.Combine(_root, "multi", "cache2");
        var second = CreateSchemaEntry("Other", "Logs");
        second.TableNotes = new Dictionary<string, List<string>> { ["Logs"] = ["Second directory note"] };
        await NotesTestSupport.WriteLegacyCacheEntryAsync(secondDirectory, second);
        config.SchemaCache!.Path = secondDirectory;

        await manager.ClearOfflineDataAsync(config, null, null, null, CancellationToken.None);

        var document = await notesStore.ReadAsync(config, CancellationToken.None);
        Assert.Equal(["First directory note"], document.GetNotes(NoteScope.ForTable(ClusterUrl, Database, "StormEvents")).Select(note => note.Text));
        Assert.Equal(["Second directory note"], document.GetNotes(NoteScope.ForTable(ClusterUrl, "Other", "Logs")).Select(note => note.Text));
        Assert.Equal(2, Directory.GetFiles(Path.Combine(_root, "multi", "home"), "notes-migration-backup-*.json").Length);
        Assert.Empty(Directory.GetFiles(secondDirectory, "*.json"));
    }

    [Fact]
    public async Task ClearTableNotesAsync_WithoutTable_ClearsOnlyTableScopes()
    {
        var (manager, notesStore, config) = CreateEnvironment("a");
        _ = await manager.AddTableNoteAsync(config, ClusterUrl, Database, "StormEvents", "Table note", CancellationToken.None);
        await notesStore.UpdateAsync(
            config,
            document => document.AddNoteIfMissing(NoteScope.ForDatabase(ClusterUrl, Database), new NoteEntry { Text = "Database note" }),
            CancellationToken.None);

        var output = await manager.ClearTableNotesAsync(config, null, null, null, CancellationToken.None);

        var document = await notesStore.ReadAsync(config, CancellationToken.None);
        Assert.Equal("Cleared 1 table notes.", output.Message);
        Assert.Equal(["Database note"], document.Scopes.SelectMany(scope => scope.Notes).Select(note => note.Text));
    }

    private string CacheDirectory(string name) => Path.Combine(_root, name, "cache");

    private (TableOfflineDataManager Manager, FileNotesStore NotesStore, KustoConfig Config) CreateEnvironment(
        string name,
        Func<string, TabularData>? managementCommandHandler = null)
    {
        var cacheDirectory = CacheDirectory(name);
        Directory.CreateDirectory(cacheDirectory);
        var notesStore = NotesTestSupport.CreateStore(Path.Combine(_root, name, "home", "notes.json"));
        var manager = new TableOfflineDataManager(
            new RecordingKustoService(managementCommandHandler ?? (_ => throw new InvalidOperationException("Unexpected command."))),
            CreateStore(),
            notesStore,
            NullLogger<TableOfflineDataManager>.Instance);
        var config = new KustoConfig
        {
            SchemaCache = new SchemaCacheConfig
            {
                Enabled = true,
                Path = cacheDirectory
            }
        };

        return (manager, notesStore, config);
    }

    private static OfflineTableDataStore CreateStore()
        => new(TestIsolation.CreateSchemaCacheResolver(), NullLogger<OfflineTableDataStore>.Instance);

    private static DatabaseSchemaCacheEntry CreateSchemaEntry(string database, params string[] tables)
    {
        return new DatabaseSchemaCacheEntry
        {
            CacheFormatVersion = 1,
            ClusterUrl = ClusterUrl,
            DatabaseName = database,
            CachedAtUtc = DateTimeOffset.UtcNow,
            SchemaVersion = "v1.1",
            SchemaJson = NotesTestSupport.CreateSchemaJson(database, tables)
        };
    }

    private sealed class RecordingKustoService(Func<string, TabularData> managementCommandHandler) : IKustoService
    {
        private readonly Func<string, TabularData> _managementCommandHandler = managementCommandHandler;

        public Task<TabularData> ExecuteManagementCommandAsync(
            ResolvedCluster cluster,
            string? database,
            string command,
            IReadOnlyDictionary<string, string>? queryParameters,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(_managementCommandHandler(command));
        }

        public Task<QueryExecutionResult> ExecuteQueryAsync(
            ResolvedCluster cluster,
            string database,
            string query,
            bool includeStatistics,
            CancellationToken cancellationToken)
        {
            throw new NotSupportedException();
        }
    }
}
