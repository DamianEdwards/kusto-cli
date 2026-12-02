using System.Text.Json;

namespace Kusto.Cli.Tests;

public sealed class FileNotesStoreTests : IDisposable
{
    private const string ClusterUrl = "https://help.kusto.windows.net";
    private const string Database = "Samples";

    private readonly string _root = NotesTestSupport.CreateTemporaryDirectory();

    private string CacheDirectory => Path.Combine(_root, "cache");
    private string NotesPath => Path.Combine(_root, "home", "notes.json");
    private string HomeDirectory => Path.Combine(_root, "home");

    public void Dispose() => NotesTestSupport.DeleteDirectory(_root);

    [Fact]
    public async Task ReadAsync_MigratesLegacyNotesWritesBackupAndStripsCache()
    {
        await WriteLegacyEntriesAsync();
        var stderr = new StringWriter();
        var store = NotesTestSupport.CreateStore(NotesPath, standardError: stderr);
        var config = CreateConfig();

        var document = await store.ReadAsync(config, CancellationToken.None);

        Assert.Contains(MarkerFor(CacheDirectory), document.Migrations);
        Assert.Equal(
            ["First", "Second"],
            document.GetNotes(NoteScope.ForTable(ClusterUrl, Database, "StormEvents")).Select(note => note.Text));
        Assert.Equal(
            ["Notes only"],
            document.GetNotes(NoteScope.ForTable(ClusterUrl, "Other", "Logs")).Select(note => note.Text));
        Assert.All(document.Scopes.SelectMany(scope => scope.Notes), note => Assert.Null(note.CreatedAtUtc));

        // Persisted with the marker as the commit point.
        var persisted = JsonSerializer.Deserialize(await File.ReadAllTextAsync(NotesPath), KustoJsonSerializerContext.Default.NotesDocument)!;
        Assert.Contains(MarkerFor(CacheDirectory), persisted.Migrations);
        Assert.Equal(3, persisted.CountNotes());

        // Backup in the v1 export shape that table --import-offline-data accepts.
        var backupPath = Assert.Single(Directory.GetFiles(HomeDirectory, "notes-migration-backup-*.json"));
        var backup = JsonSerializer.Deserialize(await File.ReadAllTextAsync(backupPath), KustoJsonSerializerContext.Default.OfflineTableDataExport)!;
        Assert.Equal(1, backup.FormatVersion);
        Assert.Equal(2, backup.Entries.Count);
        Assert.All(backup.Entries, entry => Assert.True(string.IsNullOrEmpty(entry.SchemaJson)));
        Assert.Equal(["First", "Second"], backup.Entries.Single(entry => entry.DatabaseName == Database).TableNotes!["StormEvents"]);

        // Cache entry with schema is kept without notes; the notes-only entry is removed.
        var cacheEntryJson = await File.ReadAllTextAsync(NotesTestSupport.GetCachePath(CacheDirectory, ClusterUrl, Database));
        Assert.DoesNotContain("tableNotes", cacheEntryJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("StormEvents", cacheEntryJson, StringComparison.Ordinal);
        Assert.False(File.Exists(NotesTestSupport.GetCachePath(CacheDirectory, ClusterUrl, "Other")));

        Assert.Contains($"Moved 3 table notes to {NotesPath}. A backup was saved to {backupPath}.", stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadAsync_WhenAlreadyMigrated_IsNoOp()
    {
        await WriteLegacyEntriesAsync();
        var config = CreateConfig();
        _ = await NotesTestSupport.CreateStore(NotesPath).ReadAsync(config, CancellationToken.None);

        // Simulate an older kusto version writing legacy notes again after migration.
        await NotesTestSupport.WriteLegacyCacheEntryAsync(CacheDirectory, CreateLegacyEntry("Other", "", ("Logs", ["Written later"])));
        var stderr = new StringWriter();
        var document = await NotesTestSupport.CreateStore(NotesPath, standardError: stderr).ReadAsync(config, CancellationToken.None);

        Assert.Equal(3, document.CountNotes());
        Assert.Single(Directory.GetFiles(HomeDirectory, "notes-migration-backup-*.json"));
        Assert.Equal(string.Empty, stderr.ToString());
    }

    [Fact]
    public async Task ReadAsync_WhenNoLegacyNotes_ReturnsEmptyWithoutLockingOrWriting()
    {
        var stderr = new StringWriter();
        var store = NotesTestSupport.CreateStore(NotesPath, standardError: stderr);

        var document = await store.ReadAsync(CreateConfig(), CancellationToken.None);

        Assert.Equal(0, document.CountNotes());
        Assert.False(Directory.Exists(HomeDirectory));
        Assert.Equal(string.Empty, stderr.ToString());
    }

    [Fact]
    public async Task ReadAsync_InReadOnlyLocation_WorksWithoutLegacyNotes()
    {
        // A file where the notes directory should be makes every lock or write fail, like a read-only location.
        Directory.CreateDirectory(_root);
        await File.WriteAllTextAsync(HomeDirectory, "not a directory");
        var store = NotesTestSupport.CreateStore(NotesPath);

        var document = await store.ReadAsync(CreateConfig(), CancellationToken.None);

        Assert.Equal(0, document.CountNotes());
    }

    [Fact]
    public async Task ReadAsync_WhenMigrationCannotWrite_ReturnsReadOnlyViewAndRetriesLater()
    {
        await WriteLegacyEntriesAsync();
        Directory.CreateDirectory(_root);
        await File.WriteAllTextAsync(HomeDirectory, "not a directory");
        var config = CreateConfig();

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var view = await NotesTestSupport.CreateStore(NotesPath).ReadAsync(config, CancellationToken.None);
        stopwatch.Stop();

        Assert.Equal(3, view.CountNotes());
        Assert.DoesNotContain(MarkerFor(CacheDirectory), view.Migrations);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2), $"Read took {stopwatch.Elapsed}.");

        // Writes still fail with an actionable message.
        var error = await Assert.ThrowsAsync<UserFacingException>(() =>
            NotesTestSupport.CreateStore(NotesPath).UpdateAsync(config, _ => true, CancellationToken.None));
        Assert.Contains("notes directory", error.Message, StringComparison.Ordinal);

        // Once the location is writable, the next read migrates for real.
        File.Delete(HomeDirectory);
        var migrated = await NotesTestSupport.CreateStore(NotesPath).ReadAsync(config, CancellationToken.None);
        Assert.Contains(MarkerFor(CacheDirectory), migrated.Migrations);
        Assert.True(File.Exists(NotesPath));
    }

    [Fact]
    public async Task UpdateAsync_WhenLockIsAccessDenied_FailsFast()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Directory.CreateDirectory(HomeDirectory);
        var lockPath = NotesPath + ".lock";
        await File.WriteAllTextAsync(lockPath, string.Empty);
        File.SetAttributes(lockPath, FileAttributes.ReadOnly);
        try
        {
            var store = NotesTestSupport.CreateStore(NotesPath);
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();

            var error = await Assert.ThrowsAsync<UserFacingException>(() =>
                store.UpdateAsync(CreateConfig(), _ => true, CancellationToken.None));

            Assert.Contains("Check that its directory is writable", error.Message, StringComparison.Ordinal);
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1), $"Lock attempt took {stopwatch.Elapsed}.");
        }
        finally
        {
            File.SetAttributes(lockPath, FileAttributes.Normal);
        }
    }

    [Fact]
    public async Task ReadAsync_WhenPartiallyMigratedNotesExist_DoesNotDuplicate()
    {
        await WriteLegacyEntriesAsync();
        Directory.CreateDirectory(HomeDirectory);
        var existing = new NotesDocument();
        existing.AddNoteIfMissing(NoteScope.Global, new NoteEntry { Text = "Global note" });
        existing.AddNoteIfMissing(NoteScope.ForTable(ClusterUrl, Database, "stormevents"), new NoteEntry { Text = "First" });
        await File.WriteAllTextAsync(NotesPath, JsonSerializer.Serialize(existing, KustoJsonSerializerContext.Default.NotesDocument));

        var document = await NotesTestSupport.CreateStore(NotesPath).ReadAsync(CreateConfig(), CancellationToken.None);

        Assert.Equal(["Global note"], document.GetNotes(NoteScope.Global).Select(note => note.Text));
        Assert.Equal(
            ["First", "Second"],
            document.GetNotes(NoteScope.ForTable(ClusterUrl, Database, "StormEvents")).Select(note => note.Text));
        Assert.Equal(4, document.CountNotes());
    }

    [Fact]
    public async Task ReadAsync_HonorsSchemaCachePathEnvironmentVariableAndDisabledCache()
    {
        await WriteLegacyEntriesAsync();
        var resolver = new SchemaCacheSettingsResolver(name =>
            name == SchemaCacheSettingsResolver.CachePathEnvironmentVariable ? CacheDirectory : null);
        var config = new KustoConfig { SchemaCache = new SchemaCacheConfig { Enabled = false } };

        var document = await NotesTestSupport.CreateStore(NotesPath, resolver).ReadAsync(config, CancellationToken.None);

        Assert.Equal(3, document.CountNotes());
    }

    [Fact]
    public async Task ReadAsync_SkipsCorruptLegacyCacheFiles()
    {
        await WriteLegacyEntriesAsync();
        await File.WriteAllTextAsync(Path.Combine(CacheDirectory, "corrupt.json"), "{ not json");

        var document = await NotesTestSupport.CreateStore(NotesPath).ReadAsync(CreateConfig(), CancellationToken.None);

        Assert.Equal(3, document.CountNotes());
        Assert.True(File.Exists(Path.Combine(CacheDirectory, "corrupt.json")));
    }

    [Fact]
    public async Task UpdateAsync_ConcurrentWritersSerializeWithoutLosingNotes()
    {
        const int writerCount = 12;
        var config = CreateConfig();

        await Task.WhenAll(Enumerable.Range(0, writerCount).Select(index => Task.Run(() =>
            NotesTestSupport.CreateStore(NotesPath).UpdateAsync(
                config,
                document => document.AddNoteIfMissing(NoteScope.Global, new NoteEntry { Text = $"Note {index}" }),
                CancellationToken.None))));

        var document = await NotesTestSupport.CreateStore(NotesPath).ReadAsync(config, CancellationToken.None);
        Assert.Equal(writerCount, document.GetNotes(NoteScope.Global).Count);
        if (OperatingSystem.IsWindows())
        {
            Assert.False(File.Exists(NotesPath + ".lock"));
        }
    }

    [Fact]
    public async Task UpdateAsync_WhenLockIsHeld_FailsWithActionableMessage()
    {
        Directory.CreateDirectory(HomeDirectory);
        await using var heldLock = new FileStream(NotesPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var store = NotesTestSupport.CreateStore(NotesPath, lockTimeout: TimeSpan.FromMilliseconds(200));

        var exception = await Assert.ThrowsAsync<UserFacingException>(() =>
            store.UpdateAsync(CreateConfig(), _ => true, CancellationToken.None));

        Assert.Equal("Notes are being updated by another kusto process; try again.", exception.Message);
    }

    [Fact]
    public async Task CorruptNotesFile_IsNotOverwrittenOnReadAndIsMovedAsideOnWrite()
    {
        Directory.CreateDirectory(HomeDirectory);
        await File.WriteAllTextAsync(NotesPath, "{ corrupt");
        var stderr = new StringWriter();
        var store = NotesTestSupport.CreateStore(NotesPath, standardError: stderr);
        var config = CreateConfig();

        var document = await store.ReadAsync(config, CancellationToken.None);

        Assert.Equal(0, document.CountNotes());
        Assert.Equal("{ corrupt", await File.ReadAllTextAsync(NotesPath));
        Assert.Contains("could not be read", stderr.ToString(), StringComparison.Ordinal);

        await store.UpdateAsync(
            config,
            doc => doc.AddNoteIfMissing(NoteScope.Global, new NoteEntry { Text = "Fresh" }),
            CancellationToken.None);

        var corruptCopy = Assert.Single(Directory.GetFiles(HomeDirectory, "notes.json.corrupt-*"));
        Assert.Equal("{ corrupt", await File.ReadAllTextAsync(corruptCopy));
        Assert.Contains($"was moved to '{corruptCopy}'", stderr.ToString(), StringComparison.Ordinal);
        Assert.Equal(["Fresh"], (await store.ReadAsync(config, CancellationToken.None)).GetNotes(NoteScope.Global).Select(note => note.Text));
    }

    [Fact]
    public async Task ReadAsync_WhenWrittenByNewerVersion_Fails()
    {
        Directory.CreateDirectory(HomeDirectory);
        await File.WriteAllTextAsync(NotesPath, """{ "formatVersion": 99, "scopes": [] }""");

        var exception = await Assert.ThrowsAsync<UserFacingException>(() =>
            NotesTestSupport.CreateStore(NotesPath).ReadAsync(CreateConfig(), CancellationToken.None));

        Assert.Contains("newer version of kusto", exception.Message, StringComparison.Ordinal);
        Assert.Contains("kusto update", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UpdateAsync_NormalizesScopesAndKeepsSequentialOrder()
    {
        var config = CreateConfig();
        var store = NotesTestSupport.CreateStore(NotesPath);

        await store.UpdateAsync(config, document =>
        {
            document.GetOrAddScope(NoteScope.ForTable("https://HELP.kusto.windows.net/", " Samples ", "StormEvents")).Notes.Add(new NoteEntry { Text = " one " });
            document.GetOrAddScope(NoteScope.ForDatabase(ClusterUrl, Database));
            return true;
        }, CancellationToken.None);
        await store.UpdateAsync(config, document =>
        {
            document.GetOrAddScope(NoteScope.ForTable(ClusterUrl, "samples", "stormevents")).Notes.Add(new NoteEntry { Text = "two" });
            return true;
        }, CancellationToken.None);

        var persisted = JsonSerializer.Deserialize(await File.ReadAllTextAsync(NotesPath), KustoJsonSerializerContext.Default.NotesDocument)!;
        var scope = Assert.Single(persisted.Scopes);
        Assert.Equal(ClusterUrl, scope.ClusterUrl);
        Assert.Equal("Samples", scope.Database);
        Assert.Equal(["one", "two"], scope.Notes.Select(note => note.Text));
    }

    [Fact]
    public async Task BareMarkerFromOlderBuilds_CoversOnlyTheDefaultCacheDirectory()
    {
        var resolver = new SchemaCacheSettingsResolver(
            name => name == "XDG_CACHE_HOME" ? Path.Combine(_root, "xdg") : null,
            _ => Path.Combine(_root, "appdata"),
            () => Path.Combine(_root, "userhome"));
        var defaultDirectory = resolver.ResolveDefaultCacheDirectoryPath();
        Directory.CreateDirectory(HomeDirectory);
        var bare = new NotesDocument { Migrations = [FileNotesStore.SchemaCacheTableNotesMigration] };
        await File.WriteAllTextAsync(NotesPath, JsonSerializer.Serialize(bare, KustoJsonSerializerContext.Default.NotesDocument));
        await NotesTestSupport.WriteLegacyCacheEntryAsync(defaultDirectory, CreateLegacyEntry(Database, "", ("StormEvents", ["Already migrated"])));
        await WriteLegacyEntriesAsync();

        var atDefault = await NotesTestSupport.CreateStore(NotesPath, resolver).ReadAsync(new KustoConfig(), CancellationToken.None);
        var atCustom = await NotesTestSupport.CreateStore(NotesPath, resolver).ReadAsync(CreateConfig(), CancellationToken.None);

        Assert.Equal(0, atDefault.CountNotes());
        Assert.Equal(3, atCustom.CountNotes());
        Assert.Contains(MarkerFor(CacheDirectory), atCustom.Migrations);
    }

    private static string MarkerFor(string cacheDirectory)
        => FileNotesStore.GetMigrationMarker(FileNotesStore.NormalizeCacheDirectory(cacheDirectory));

    private KustoConfig CreateConfig()
        => new() { SchemaCache = new SchemaCacheConfig { Enabled = true, Path = CacheDirectory } };

    private async Task WriteLegacyEntriesAsync()
    {
        await NotesTestSupport.WriteLegacyCacheEntryAsync(
            CacheDirectory,
            CreateLegacyEntry(Database, NotesTestSupport.CreateSchemaJson(Database, "StormEvents"), ("StormEvents", ["First", "Second"])));
        await NotesTestSupport.WriteLegacyCacheEntryAsync(
            CacheDirectory,
            CreateLegacyEntry("Other", "", ("Logs", ["Notes only"])));
    }

    private static DatabaseSchemaCacheEntry CreateLegacyEntry(string database, string schemaJson, params (string Table, List<string> Notes)[] notes)
    {
        return new DatabaseSchemaCacheEntry
        {
            CacheFormatVersion = 1,
            ClusterUrl = ClusterUrl,
            DatabaseName = database,
            CachedAtUtc = DateTimeOffset.UtcNow,
            SchemaVersion = "v1.1",
            SchemaJson = schemaJson,
            TableNotes = notes.ToDictionary(item => item.Table, item => item.Notes, StringComparer.OrdinalIgnoreCase)
        };
    }
}
