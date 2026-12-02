using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Kusto.Cli;

/// <summary>
/// Persists user-authored notes in a single JSON file (<c>notes.json</c> in the app home directory).
/// Reads are lock-free; writes take an exclusive lock file and replace the file atomically.
/// The first access migrates table notes that earlier versions stored in the schema cache.
/// </summary>
public sealed class FileNotesStore : INotesStore
{
    public const string SchemaCacheTableNotesMigration = "schema-cache-table-notes";

    private static readonly TimeSpan DefaultLockTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxLockRetryDelay = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan AccessDeniedRetryWindow = TimeSpan.FromMilliseconds(100);

    private readonly OfflineTableDataStore _legacyStore;
    private readonly TextWriter _standardError;
    private readonly ILogger<FileNotesStore> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _lockTimeout;
    private bool _reportedUnreadableFile;

    public FileNotesStore(
        string notesPath,
        OfflineTableDataStore legacyStore,
        TextWriter standardError,
        ILogger<FileNotesStore> logger,
        TimeProvider? timeProvider = null,
        TimeSpan? lockTimeout = null)
    {
        NotesPath = Path.GetFullPath(notesPath);
        _legacyStore = legacyStore;
        _standardError = standardError;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _lockTimeout = lockTimeout ?? DefaultLockTimeout;
    }

    public string NotesPath { get; }

    private string LockPath => NotesPath + ".lock";

    private string NotesDirectory => Path.GetDirectoryName(NotesPath)!;

    public async Task<NotesDocument> ReadAsync(KustoConfig config, CancellationToken cancellationToken)
    {
        var loaded = await LoadAsync(cancellationToken);
        if (loaded.Status == LoadStatus.Corrupt)
        {
            ReportUnreadableFileOnRead();
            return new NotesDocument();
        }

        if (loaded.Status == LoadStatus.Loaded && HasMigrationMarker(loaded.Document!, config))
        {
            return loaded.Document!;
        }

        // Nothing to migrate: never lock or write on a read, so read-only notes locations keep working.
        if (!await _legacyStore.HasLegacyTableNotesAsync(config, cancellationToken))
        {
            return loaded.Document ?? new NotesDocument();
        }

        // Legacy notes exist: escalate to a locked migration write.
        try
        {
            var (document, _) = await UpdateCoreAsync<bool>(config, update: null, cancellationToken);
            return document;
        }
        catch (UserFacingException ex) when (ex.InnerException is IOException or UnauthorizedAccessException)
        {
            // The marker stays unset so a later run retries; meanwhile show existing and legacy notes together.
            _logger.LogWarning(ex, "Could not migrate legacy table notes into {NotesPath}; showing them read-only.", NotesPath);
            var view = loaded.Document ?? new NotesDocument();
            MergeLegacyNotes(view, await ReadLegacyEntriesAsync(config, cancellationToken));
            return view;
        }
    }

    private async Task<IReadOnlyList<DatabaseSchemaCacheEntry>> ReadLegacyEntriesAsync(KustoConfig config, CancellationToken cancellationToken)
    {
        try
        {
            return [.. (await _legacyStore.ReadAllEntriesAsync(config, cancellationToken))
                .Where(entry => entry.TableNotes is { Count: > 0 })
                .OrderBy(entry => entry.ClusterUrl, StringComparer.OrdinalIgnoreCase)
                .ThenBy(entry => entry.DatabaseName, StringComparer.OrdinalIgnoreCase)];
        }
        catch (Exception ex) when (ex is UserFacingException or IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not read legacy table notes from the schema cache.");
            return [];
        }
    }

    private static int MergeLegacyNotes(NotesDocument document, IReadOnlyList<DatabaseSchemaCacheEntry> legacyEntries)
    {
        var count = 0;
        foreach (var entry in legacyEntries)
        {
            foreach (var (tableName, notes) in entry.TableNotes!)
            {
                var scope = NoteScope.ForTable(entry.ClusterUrl, entry.DatabaseName, tableName);
                foreach (var note in notes)
                {
                    count++;
                    document.AddNoteIfMissing(scope, new NoteEntry { Text = note });
                }
            }
        }

        return count;
    }

    public async Task<NotesDocument> EnsureMigratedAsync(KustoConfig config, CancellationToken cancellationToken)
    {
        var loaded = await LoadAsync(cancellationToken);
        if (loaded.Status == LoadStatus.Loaded && HasMigrationMarker(loaded.Document!, config))
        {
            return loaded.Document!;
        }

        if (!await _legacyStore.HasLegacyTableNotesAsync(config, cancellationToken))
        {
            if (loaded.Status == LoadStatus.Corrupt)
            {
                ReportUnreadableFileOnRead();
            }

            return loaded.Document ?? new NotesDocument();
        }

        // Lock and write failures propagate: the caller must not touch the schema cache until notes are safe.
        var (document, _) = await UpdateCoreAsync<bool>(config, update: null, cancellationToken);
        if (!HasMigrationMarker(document, config))
        {
            throw new UserFacingException(
                $"Table notes saved by an earlier kusto version couldn't be moved into '{NotesPath}', so the offline data that holds them was left unchanged. Check that the notes file and its folder are readable and writable, then try again.");
        }

        return document;
    }

    public async Task<T> UpdateAsync<T>(
        KustoConfig config,
        Func<NotesDocument, T> update,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(update);
        var (_, result) = await UpdateCoreAsync(config, update, cancellationToken);
        return result;
    }

    private async Task<(NotesDocument Document, T Result)> UpdateCoreAsync<T>(
        KustoConfig config,
        Func<NotesDocument, T>? update,
        CancellationToken cancellationToken)
    {
        using var lockHandle = await AcquireLockAsync(cancellationToken);

        // Re-read under the lock: another process may have written or migrated since our lock-free read.
        var loaded = await LoadAsync(cancellationToken);
        var document = loaded.Document ?? new NotesDocument();
        var corruptFilePending = loaded.Status == LoadStatus.Corrupt;
        if (corruptFilePending && update is null)
        {
            ReportUnreadableFileOnRead();
            return (document, default!);
        }

        if (!HasMigrationMarker(document, config))
        {
            var migration = await PrepareMigrationAsync(config, document, cancellationToken);
            if (migration is not null)
            {
                if (corruptFilePending)
                {
                    MoveCorruptFileAside();
                    corruptFilePending = false;
                }

                // Writing notes.json with the migration marker is the commit point.
                await WriteDocumentAsync(document, cancellationToken);
                await CompleteMigrationAsync(config, migration, cancellationToken);
            }
        }

        if (update is null)
        {
            return (document, default!);
        }

        var result = update(document);
        if (corruptFilePending)
        {
            MoveCorruptFileAside();
        }

        await WriteDocumentAsync(document, cancellationToken);
        return (document, result);
    }

    /// <summary>
    /// Whether legacy notes in the active schema-cache directory were migrated. Markers are per directory
    /// (<c>schema-cache-table-notes:&lt;dir&gt;</c>), so switching cache directories migrates the new one too. A bare
    /// marker from older builds only covers the default cache directory. When the cache directory can't be resolved,
    /// its notes can't be read either, so there's nothing to migrate.
    /// </summary>
    private bool HasMigrationMarker(NotesDocument document, KustoConfig config)
    {
        string cacheDirectory;
        try
        {
            cacheDirectory = NormalizeCacheDirectory(_legacyStore.ResolveCacheDirectory(config));
        }
        catch (UserFacingException)
        {
            return true;
        }

        if (document.Migrations.Contains(GetMigrationMarker(cacheDirectory), StringComparer.Ordinal))
        {
            return true;
        }

        return document.Migrations.Contains(SchemaCacheTableNotesMigration, StringComparer.OrdinalIgnoreCase) &&
            _legacyStore.TryResolveDefaultCacheDirectory() is { } defaultDirectory &&
            string.Equals(NormalizeCacheDirectory(defaultDirectory), cacheDirectory, StringComparison.Ordinal);
    }

    internal static string GetMigrationMarker(string normalizedCacheDirectory)
        => $"{SchemaCacheTableNotesMigration}:{normalizedCacheDirectory}";

    internal static string NormalizeCacheDirectory(string directory)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        return OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? full.ToLowerInvariant() : full;
    }

    private async Task<LoadResult> LoadAsync(CancellationToken cancellationToken)
    {
        NotesDocument? document;
        try
        {
            await using var stream = new FileStream(
                NotesPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            document = await JsonSerializer.DeserializeAsync(
                stream,
                KustoJsonSerializerContext.Default.NotesDocument,
                cancellationToken);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new LoadResult(LoadStatus.Missing, null);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Notes file {NotesPath} could not be parsed.", NotesPath);
            return new LoadResult(LoadStatus.Corrupt, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new UserFacingException($"Could not read saved notes from '{NotesPath}'. Check that the file is accessible.", ex);
        }

        if (document is null || document.FormatVersion < 1)
        {
            _logger.LogWarning("Notes file {NotesPath} does not contain a valid notes document.", NotesPath);
            return new LoadResult(LoadStatus.Corrupt, null);
        }

        if (document.FormatVersion > NotesDocument.CurrentFormatVersion)
        {
            throw new UserFacingException(
                $"Saved notes in '{NotesPath}' were written by a newer version of kusto. Run 'kusto update' to use them.");
        }

        try
        {
            Normalize(document);
        }
        catch (UserFacingException ex)
        {
            _logger.LogWarning(ex, "Notes file {NotesPath} contains an invalid note scope.", NotesPath);
            return new LoadResult(LoadStatus.Corrupt, null);
        }

        return new LoadResult(LoadStatus.Loaded, document);
    }

    private static void Normalize(NotesDocument document)
    {
        document.Migrations = (document.Migrations ?? [])
            .Where(migration => !string.IsNullOrWhiteSpace(migration))
            .Select(migration => migration.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var normalizedScopes = new List<NoteScopeEntry>();
        foreach (var entry in document.Scopes ?? [])
        {
            if (entry is null)
            {
                continue;
            }

            var scope = NoteScope.Create(entry.ClusterUrl, entry.Database, entry.Table);
            var notes = (entry.Notes ?? [])
                .Where(note => note is not null && !string.IsNullOrWhiteSpace(note.Text))
                .ToList();
            foreach (var note in notes)
            {
                note.Text = note.Text.Trim();
            }

            if (notes.Count == 0)
            {
                continue;
            }

            var existing = normalizedScopes.FirstOrDefault(candidate => candidate.GetScope() == scope);
            if (existing is not null)
            {
                existing.Notes.AddRange(notes);
                continue;
            }

            normalizedScopes.Add(new NoteScopeEntry
            {
                ClusterUrl = scope.ClusterUrl,
                Database = scope.Database,
                Table = scope.Table,
                Notes = notes
            });
        }

        document.Scopes = normalizedScopes;
    }

    private async Task<MigrationResult?> PrepareMigrationAsync(
        KustoConfig config,
        NotesDocument document,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<DatabaseSchemaCacheEntry> entries;
        string cacheDirectory;
        try
        {
            cacheDirectory = NormalizeCacheDirectory(_legacyStore.ResolveCacheDirectory(config));
            entries = await _legacyStore.ReadAllEntriesAsync(config, cancellationToken);
        }
        catch (Exception ex) when (ex is UserFacingException or IOException or UnauthorizedAccessException)
        {
            // Leave the marker unset so the migration is retried by a later command.
            _logger.LogWarning(ex, "Skipping migration of legacy table notes because the schema cache could not be read.");
            return null;
        }

        var legacyEntries = entries
            .Where(entry => entry.TableNotes is { Count: > 0 })
            .OrderBy(entry => entry.ClusterUrl, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.DatabaseName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        string? backupPath = null;
        var legacyNoteCount = 0;
        if (legacyEntries.Count > 0)
        {
            try
            {
                backupPath = await WriteMigrationBackupAsync(legacyEntries, cancellationToken);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Skipping migration of legacy table notes because the backup file could not be written.");
                return null;
            }

            foreach (var entry in legacyEntries)
            {
                legacyNoteCount += entry.TableNotes!.Values.Sum(notes => notes.Count);
            }

            MergeLegacyNotes(document, legacyEntries);
        }

        document.Migrations.Add(GetMigrationMarker(cacheDirectory));
        return new MigrationResult(legacyEntries, legacyNoteCount, backupPath);
    }

    private async Task<string> WriteMigrationBackupAsync(
        IReadOnlyList<DatabaseSchemaCacheEntry> legacyEntries,
        CancellationToken cancellationToken)
    {
        var payload = new OfflineTableDataExport
        {
            FormatVersion = 1,
            Entries =
            [
                .. legacyEntries.Select(entry => new DatabaseSchemaCacheEntry
                {
                    CacheFormatVersion = 1,
                    ClusterUrl = entry.ClusterUrl,
                    DatabaseName = entry.DatabaseName,
                    CachedAtUtc = entry.CachedAtUtc,
                    TableNotes = entry.TableNotes!.ToDictionary(
                        pair => pair.Key,
                        pair => pair.Value.ToList(),
                        StringComparer.OrdinalIgnoreCase)
                })
            ]
        };

        Directory.CreateDirectory(NotesDirectory);
        var timestamp = _timeProvider.GetUtcNow().ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var (stream, backupPath) = CreateUniqueFile($"notes-migration-backup-{timestamp}", ".json");
        await using (stream)
        {
            await JsonSerializer.SerializeAsync(
                stream,
                payload,
                KustoJsonSerializerContext.Default.OfflineTableDataExport,
                cancellationToken);
        }

        return backupPath;
    }

    private (FileStream Stream, string Path) CreateUniqueFile(string baseName, string extension)
    {
        for (var attempt = 1; ; attempt++)
        {
            var name = attempt == 1 ? baseName : $"{baseName}-{attempt.ToString(CultureInfo.InvariantCulture)}";
            var path = Path.Combine(NotesDirectory, name + extension);
            try
            {
                return (new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None), path);
            }
            catch (IOException) when (File.Exists(path) && attempt < 100)
            {
            }
        }
    }

    private async Task CompleteMigrationAsync(
        KustoConfig config,
        MigrationResult migration,
        CancellationToken cancellationToken)
    {
        if (migration.LegacyEntries.Count == 0)
        {
            return;
        }

        // Best effort: leftover legacy notes are ignored once the marker is set and are dropped
        // whenever the cache entry is next written.
        foreach (var entry in migration.LegacyEntries)
        {
            try
            {
                entry.TableNotes = null;
                if (string.IsNullOrWhiteSpace(entry.SchemaJson))
                {
                    await _legacyStore.DeleteEntryAsync(config, entry.ClusterUrl, entry.DatabaseName, cancellationToken);
                }
                else
                {
                    await _legacyStore.WriteEntryAsync(config, entry, cancellationToken, legacyNotesMigrated: true);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Failed to remove migrated notes from the schema cache entry for {ClusterUrl}/{Database}.", entry.ClusterUrl, entry.DatabaseName);
            }
        }

        _logger.LogInformation(
            "Migrated {NoteCount} table notes from the schema cache to {NotesPath}; backup at {BackupPath}.",
            migration.LegacyNoteCount,
            NotesPath,
            migration.BackupPath);
        WriteStandardError(
            $"kusto: Moved {migration.LegacyNoteCount.ToString(CultureInfo.InvariantCulture)} table notes to {NotesPath}. A backup was saved to {migration.BackupPath}.");
    }

    private async Task WriteDocumentAsync(NotesDocument document, CancellationToken cancellationToken)
    {
        document.FormatVersion = NotesDocument.CurrentFormatVersion;
        Normalize(document);

        var temporaryPath = $"{NotesPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(NotesDirectory);
            await using (var stream = File.Create(temporaryPath))
            {
                await JsonSerializer.SerializeAsync(
                    stream,
                    document,
                    KustoJsonSerializerContext.Default.NotesDocument,
                    cancellationToken);
            }

            File.Move(temporaryPath, NotesPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new UserFacingException($"Could not save notes to '{NotesPath}'. Check that the file is writable.", ex);
        }
        finally
        {
            try
            {
                if (File.Exists(temporaryPath))
                {
                    File.Delete(temporaryPath);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "Failed to clean up temporary notes file {TemporaryPath}.", temporaryPath);
            }
        }
    }

    private void MoveCorruptFileAside()
    {
        var timestamp = _timeProvider.GetUtcNow().ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var baseName = $"{Path.GetFileName(NotesPath)}.corrupt-{timestamp}";
        for (var attempt = 1; ; attempt++)
        {
            var name = attempt == 1 ? baseName : $"{baseName}-{attempt.ToString(CultureInfo.InvariantCulture)}";
            var destination = Path.Combine(NotesDirectory, name);
            try
            {
                File.Move(NotesPath, destination, overwrite: false);
                _logger.LogWarning("Moved unreadable notes file {NotesPath} to {Destination}.", NotesPath, destination);
                WriteStandardError($"kusto: The notes file '{NotesPath}' could not be read and was moved to '{destination}'.");
                return;
            }
            catch (IOException) when (File.Exists(destination) && attempt < 100)
            {
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new UserFacingException(
                    $"The notes file '{NotesPath}' could not be read and could not be moved aside. Fix or remove it, then try again.",
                    ex);
            }
        }
    }

    private void ReportUnreadableFileOnRead()
    {
        if (_reportedUnreadableFile)
        {
            return;
        }

        _reportedUnreadableFile = true;
        WriteStandardError(
            $"kusto: The notes file '{NotesPath}' could not be read, so saved notes are unavailable. Fix or remove it; the next notes change will move it aside.");
    }

    private void WriteStandardError(string message)
    {
        try
        {
            _standardError.WriteLine(message);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            _logger.LogDebug(ex, "Failed to write notes message to stderr.");
        }
    }

    private async Task<FileStream> AcquireLockAsync(CancellationToken cancellationToken)
    {
        try
        {
            Directory.CreateDirectory(NotesDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new UserFacingException($"Could not create the notes directory '{NotesDirectory}'.", ex);
        }

        var stopwatch = Stopwatch.StartNew();
        var delay = TimeSpan.FromMilliseconds(20);
        while (true)
        {
            try
            {
                // On Windows the lock is enforced by the OS sharing mode and the file is deleted when the last
                // handle closes (even if the process dies), so no lock file is left behind. On Unix the lock is an
                // advisory flock on the file's inode: unlinking it would let writers lock different inodes, so the
                // file stays in place there.
                return OperatingSystem.IsWindows()
                    ? new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 1, FileOptions.DeleteOnClose)
                    : new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex)
            {
                if (stopwatch.Elapsed >= _lockTimeout)
                {
                    throw new UserFacingException("Notes are being updated by another kusto process; try again.", ex);
                }
            }
            catch (UnauthorizedAccessException ex)
            {
                // Access denied is normally a permissions problem, so fail fast. The one benign case is Windows
                // briefly reporting access denied while another process's DeleteOnClose lock file is being removed;
                // that clears within microseconds, so allow only a short window rather than the full lock timeout.
                if (!OperatingSystem.IsWindows() || stopwatch.Elapsed >= AccessDeniedRetryWindow)
                {
                    throw new UserFacingException($"Could not lock the notes file '{NotesPath}'. Check that its directory is writable.", ex);
                }
            }

            await Task.Delay(delay, cancellationToken);
            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaxLockRetryDelay.Ticks));
        }
    }

    private enum LoadStatus
    {
        Missing,
        Loaded,
        Corrupt
    }

    private sealed record LoadResult(LoadStatus Status, NotesDocument? Document);

    private sealed record MigrationResult(
        IReadOnlyList<DatabaseSchemaCacheEntry> LegacyEntries,
        int LegacyNoteCount,
        string? BackupPath);
}
