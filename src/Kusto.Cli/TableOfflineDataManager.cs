using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Kusto.Cli;

public sealed class TableOfflineDataManager(
    IKustoService kustoService,
    OfflineTableDataStore offlineTableDataStore,
    INotesStore notesStore,
    ILogger<TableOfflineDataManager> logger,
    TimeProvider? timeProvider = null) : ITableOfflineDataManager
{
    private readonly IKustoService _kustoService = kustoService;
    private readonly OfflineTableDataStore _offlineTableDataStore = offlineTableDataStore;
    private readonly INotesStore _notesStore = notesStore;
    private readonly ILogger<TableOfflineDataManager> _logger = logger;
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public async Task<CliOutput> ShowTableNotesAsync(
        KustoConfig config,
        string clusterUrl,
        string database,
        string tableName,
        int? noteId,
        CancellationToken cancellationToken)
    {
        var document = await _notesStore.ReadAsync(config, cancellationToken);
        var notes = document.GetNotes(NoteScope.ForTable(clusterUrl, database, tableName));

        if (noteId is int id)
        {
            EnsurePositiveId(id, "--id");
            if (id > notes.Count)
            {
                throw new UserFacingException($"Note {id} was not found for table '{tableName}'.");
            }

            return new CliOutput
            {
                Table = BuildNotesTable([(id, notes[id - 1].Text)])
            };
        }

        if (notes.Count == 0)
        {
            return new CliOutput
            {
                Message = $"No notes found for table '{tableName}'."
            };
        }

        return new CliOutput
        {
            Table = BuildNotesTable(notes.Select((note, index) => (index + 1, note.Text)))
        };
    }

    public async Task<CliOutput> AddTableNoteAsync(
        KustoConfig config,
        string clusterUrl,
        string database,
        string tableName,
        string note,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(note))
        {
            throw new UserFacingException("The --add value cannot be empty.");
        }

        var scope = NoteScope.ForTable(clusterUrl, database, tableName);
        var now = _timeProvider.GetUtcNow();
        var noteCount = await _notesStore.UpdateAsync(config, document =>
        {
            var entry = document.GetOrAddScope(scope);
            entry.Notes.Add(new NoteEntry
            {
                Text = note.Trim(),
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            });
            return entry.Notes.Count;
        }, cancellationToken);

        return new CliOutput
        {
            Message = $"Added note {noteCount.ToString(CultureInfo.InvariantCulture)} for table '{tableName}'."
        };
    }

    public async Task<CliOutput> DeleteTableNoteAsync(
        KustoConfig config,
        string clusterUrl,
        string database,
        string tableName,
        int noteId,
        CancellationToken cancellationToken)
    {
        EnsurePositiveId(noteId, "--delete");

        var scope = NoteScope.ForTable(clusterUrl, database, tableName);
        await _notesStore.UpdateAsync(config, document =>
        {
            var entry = document.FindScope(scope);
            if (entry is null || noteId > entry.Notes.Count)
            {
                throw new UserFacingException($"Note {noteId} was not found for table '{tableName}'.");
            }

            entry.Notes.RemoveAt(noteId - 1);
            return true;
        }, cancellationToken);

        return new CliOutput
        {
            Message = $"Deleted note {noteId.ToString(CultureInfo.InvariantCulture)} from table '{tableName}'."
        };
    }

    public async Task<CliOutput> ClearTableNotesAsync(
        KustoConfig config,
        string? clusterUrl,
        string? database,
        string? tableName,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(tableName))
        {
            var scope = NoteScope.ForTable(clusterUrl!, database!, tableName);
            var existing = (await _notesStore.ReadAsync(config, cancellationToken)).GetNotes(scope);
            if (existing.Count == 0)
            {
                return new CliOutput
                {
                    Message = $"No notes found for table '{tableName}'."
                };
            }

            var cleared = await _notesStore.UpdateAsync(config, document =>
            {
                var count = document.GetNotes(scope).Count;
                document.RemoveScope(scope);
                return count;
            }, cancellationToken);

            return new CliOutput
            {
                Message = $"Cleared {cleared.ToString(CultureInfo.InvariantCulture)} notes for table '{tableName}'."
            };
        }

        var current = await _notesStore.ReadAsync(config, cancellationToken);
        if (!current.Scopes.Any(IsTableScope))
        {
            return new CliOutput
            {
                Message = "No table notes were found."
            };
        }

        var removedNotes = await _notesStore.UpdateAsync(config, document =>
        {
            var removed = document.Scopes.Where(IsTableScope).Sum(entry => entry.Notes.Count);
            document.Scopes.RemoveAll(IsTableScope);
            return removed;
        }, cancellationToken);

        return new CliOutput
        {
            Message = removedNotes == 0
                ? "No table notes were found."
                : $"Cleared {removedNotes.ToString(CultureInfo.InvariantCulture)} table notes."
        };
    }

    public async Task<CliOutput> ExportOfflineDataAsync(
        KustoConfig config,
        string filePath,
        CancellationToken cancellationToken)
    {
        var exportPath = Path.GetFullPath(filePath);
        var directory = Path.GetDirectoryName(exportPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var notesDocument = await _notesStore.ReadAsync(config, cancellationToken);
        var entries = await _offlineTableDataStore.ReadAllEntriesAsync(config, cancellationToken);
        var payload = new OfflineTableDataExport
        {
            FormatVersion = OfflineTableDataExport.CurrentFormatVersion,
            Entries =
            [
                .. entries
                    .Where(entry => !string.IsNullOrWhiteSpace(entry.SchemaJson))
                    .Select(entry =>
                    {
                        entry.TableNotes = null;
                        return entry;
                    })
                    .OrderBy(entry => entry.ClusterUrl, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(entry => entry.DatabaseName, StringComparer.OrdinalIgnoreCase)
            ],
            Notes = new NotesDocument
            {
                Scopes = notesDocument.Scopes
            }
        };

        await using var stream = File.Create(exportPath);
        await JsonSerializer.SerializeAsync(
            stream,
            payload,
            KustoJsonSerializerContext.Default.OfflineTableDataExport,
            cancellationToken);

        return new CliOutput
        {
            Message = $"Exported {payload.Entries.Count.ToString(CultureInfo.InvariantCulture)} offline data entries and {notesDocument.CountNotes().ToString(CultureInfo.InvariantCulture)} notes to '{exportPath}'."
        };
    }

    public async Task<CliOutput> ImportOfflineDataAsync(
        KustoConfig config,
        string filePath,
        CancellationToken cancellationToken)
    {
        var importPath = Path.GetFullPath(filePath);
        if (!File.Exists(importPath))
        {
            throw new UserFacingException($"Offline data file '{importPath}' was not found.");
        }

        OfflineTableDataExport? payload;
        await using (var stream = File.OpenRead(importPath))
        {
            payload = await JsonSerializer.DeserializeAsync(
                stream,
                KustoJsonSerializerContext.Default.OfflineTableDataExport,
                cancellationToken);
        }

        if (payload is null)
        {
            throw new UserFacingException("The offline data import file is empty.");
        }

        if (payload.FormatVersion is not (1 or 2))
        {
            throw new UserFacingException($"Offline data format version '{payload.FormatVersion}' is not supported.");
        }

        var entriesByKey = new Dictionary<string, DatabaseSchemaCacheEntry>(StringComparer.OrdinalIgnoreCase);
        var importedNotes = new List<(NoteScope Scope, NoteEntry Note)>();
        foreach (var entry in payload.Entries ?? [])
        {
            if (string.IsNullOrWhiteSpace(entry.ClusterUrl) || string.IsNullOrWhiteSpace(entry.DatabaseName))
            {
                throw new UserFacingException("The offline data import file contains an entry without clusterUrl or databaseName.");
            }

            var normalizedClusterUrl = ClusterUtilities.NormalizeClusterUrl(entry.ClusterUrl);
            ClusterUtilities.EnsureImportableClusterUrl(config, normalizedClusterUrl, $"Offline data file '{importPath}'");
            var databaseName = entry.DatabaseName.Trim();

            if (payload.FormatVersion == 1)
            {
                foreach (var (tableName, notes) in OfflineTableDataStore.NormalizeLegacyNotes(entry.TableNotes))
                {
                    var scope = NoteScope.ForTable(normalizedClusterUrl, databaseName, tableName);
                    importedNotes.AddRange(notes.Select(note => (scope, new NoteEntry { Text = note })));
                }
            }

            if (string.IsNullOrWhiteSpace(entry.SchemaJson))
            {
                continue;
            }

            var normalizedEntry = new DatabaseSchemaCacheEntry
            {
                CacheFormatVersion = 1,
                ClusterUrl = normalizedClusterUrl,
                DatabaseName = databaseName,
                CachedAtUtc = entry.CachedAtUtc == default ? _timeProvider.GetUtcNow() : entry.CachedAtUtc,
                SchemaVersion = entry.SchemaVersion,
                SchemaJson = entry.SchemaJson
            };

            entriesByKey[$"{normalizedEntry.ClusterUrl}|{normalizedEntry.DatabaseName}"] = normalizedEntry;
        }

        if (payload.FormatVersion == 2)
        {
            foreach (var scopeEntry in payload.Notes?.Scopes ?? [])
            {
                if (scopeEntry is null)
                {
                    continue;
                }

                NoteScope scope;
                try
                {
                    scope = NoteScope.Create(scopeEntry.ClusterUrl, scopeEntry.Database, scopeEntry.Table);
                }
                catch (UserFacingException ex)
                {
                    throw new UserFacingException($"The offline data import file contains an invalid note scope: {ex.Message}", ex);
                }

                if (scope.ClusterUrl is not null)
                {
                    ClusterUtilities.EnsureImportableClusterUrl(config, scope.ClusterUrl, $"Offline data file '{importPath}'");
                }

                importedNotes.AddRange((scopeEntry.Notes ?? [])
                    .Where(note => note is not null && !string.IsNullOrWhiteSpace(note.Text))
                    .Select(note => (scope, note)));
            }
        }

        // Legacy notes must be safely in the notes store before cache entries are rewritten.
        _ = await _notesStore.EnsureMigratedAsync(config, cancellationToken);
        var addedNotes = 0;
        if (importedNotes.Count > 0)
        {
            addedNotes = await _notesStore.UpdateAsync(
                config,
                document => importedNotes.Count(item => document.AddNoteIfMissing(item.Scope, item.Note)),
                cancellationToken);
        }

        foreach (var entry in entriesByKey.Values)
        {
            await _offlineTableDataStore.WriteEntryAsync(config, entry, cancellationToken, legacyNotesMigrated: true);
        }

        return new CliOutput
        {
            Message = $"Imported {entriesByKey.Count.ToString(CultureInfo.InvariantCulture)} offline data entries and {addedNotes.ToString(CultureInfo.InvariantCulture)} notes from '{importPath}'."
        };
    }

    public async Task<CliOutput> PurgeOfflineDataAsync(
        KustoConfig config,
        CancellationToken cancellationToken)
    {
        // Legacy notes must be safely in the notes store before cache entries are rewritten or deleted.
        var notesDocument = await _notesStore.EnsureMigratedAsync(config, cancellationToken);
        var entries = await _offlineTableDataStore.ReadAllEntriesAsync(config, cancellationToken);
        if (entries.Count == 0)
        {
            return new CliOutput
            {
                Message = "No offline table data was found."
            };
        }

        var changedDatabases = 0;
        var removedTables = 0;
        var untrustedClusters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var trackedTables = GetSchemaTableNames(entry);
            if (trackedTables.Count == 0)
            {
                await _offlineTableDataStore.DeleteEntryAsync(config, entry.ClusterUrl, entry.DatabaseName, cancellationToken);
                changedDatabases++;
                continue;
            }

            // Cache entries can come from imported files; never send a token to a host we don't recognize.
            if (!ClusterUtilities.IsTrustedClusterUrl(config, entry.ClusterUrl))
            {
                untrustedClusters.Add(entry.ClusterUrl);
                continue;
            }

            var liveTables = await GetLiveTablesAsync(config, entry.ClusterUrl, entry.DatabaseName, cancellationToken);
            var missingTables = trackedTables
                .Where(table => !liveTables.Contains(table))
                .ToList();

            if (missingTables.Count == 0)
            {
                continue;
            }

            changedDatabases++;
            removedTables += missingTables.Count;

            foreach (var missingTable in missingTables)
            {
                entry.SchemaJson = DatabaseSchemaJson.RemoveTable(entry.SchemaJson, entry.DatabaseName, missingTable);
            }

            await PersistOrDeleteAsync(config, entry, cancellationToken);
        }

        var message = removedTables == 0
            ? "No stale offline table data was found."
            : $"Purged offline data for {removedTables.ToString(CultureInfo.InvariantCulture)} tables across {changedDatabases.ToString(CultureInfo.InvariantCulture)} databases.";
        if (untrustedClusters.Count > 0)
        {
            message += $" Skipped {string.Join(", ", untrustedClusters.Order(StringComparer.OrdinalIgnoreCase).Select(url => $"'{url}'"))}: not a saved cluster or a known Kusto host. Save it with 'kusto cluster add <name> <url>' to check it.";
        }

        return new CliOutput
        {
            Message = AppendNotesKept(message, notesDocument.CountNotes() > 0)
        };
    }

    public async Task<CliOutput> ClearOfflineDataAsync(
        KustoConfig config,
        string? clusterUrl,
        string? database,
        string? tableName,
        CancellationToken cancellationToken)
    {
        // Legacy notes must be safely in the notes store before cache entries are rewritten or deleted.
        var notesDocument = await _notesStore.EnsureMigratedAsync(config, cancellationToken);

        if (!string.IsNullOrWhiteSpace(tableName))
        {
            var normalizedClusterUrl = ClusterUtilities.NormalizeClusterUrl(clusterUrl!);
            var hasTableNotes = notesDocument.GetNotes(NoteScope.ForTable(normalizedClusterUrl, database!, tableName)).Count > 0;
            var entry = await _offlineTableDataStore.TryReadEntryAsync(config, normalizedClusterUrl, database!, cancellationToken);
            var hadSchema = entry is not null &&
                GetSchemaTableNames(entry).Contains(tableName);

            if (!hadSchema)
            {
                return new CliOutput
                {
                    Message = AppendNotesKept($"No offline data found for table '{tableName}'.", hasTableNotes, tableName, normalizedClusterUrl, database)
                };
            }

            entry!.SchemaJson = DatabaseSchemaJson.RemoveTable(entry.SchemaJson, entry.DatabaseName, tableName);
            await PersistOrDeleteAsync(config, entry, cancellationToken);
            return new CliOutput
            {
                Message = AppendNotesKept($"Cleared offline data for table '{tableName}'.", hasTableNotes, tableName, normalizedClusterUrl, database)
            };
        }

        var entries = await _offlineTableDataStore.ReadAllEntriesAsync(config, cancellationToken);
        var removedDatabases = entries.Count;
        var removedTables = entries.Sum(entry => GetSchemaTableNames(entry).Count);

        foreach (var entry in entries)
        {
            await _offlineTableDataStore.DeleteEntryAsync(config, entry.ClusterUrl, entry.DatabaseName, cancellationToken);
        }

        var message = removedDatabases == 0
            ? "No offline table data was found."
            : $"Cleared offline data for {removedTables.ToString(CultureInfo.InvariantCulture)} tables across {removedDatabases.ToString(CultureInfo.InvariantCulture)} databases.";
        return new CliOutput
        {
            Message = AppendNotesKept(message, notesDocument.CountNotes() > 0)
        };
    }

    private static string AppendNotesKept(string message, bool notesExist, string? tableName = null, string? clusterUrl = null, string? database = null)
    {
        if (!notesExist)
        {
            return message;
        }

        return tableName is null
            ? $"{message} Saved notes were kept; use 'kusto notes clear' or 'kusto notes purge' to remove them."
            : $"{message} Saved notes for table '{tableName}' were kept; use 'kusto notes clear --cluster {clusterUrl} --database {database} --table {tableName}' to remove them.";
    }

    private async Task<HashSet<string>> GetLiveTablesAsync(
        KustoConfig config,
        string clusterUrl,
        string database,
        CancellationToken cancellationToken)
    {
        var result = await _kustoService.ExecuteManagementCommandAsync(
            ClusterUtilities.ResolveClusterForUrl(config, clusterUrl),
            database,
            ".show tables | project TableName",
            null,
            cancellationToken);

        var liveTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nameColumnIndex = result.TryGetColumnIndex("TableName", out var index) ? index : 0;
        foreach (var row in result.Rows)
        {
            if (nameColumnIndex >= 0 &&
                nameColumnIndex < row.Count &&
                !string.IsNullOrWhiteSpace(row[nameColumnIndex]))
            {
                liveTables.Add(row[nameColumnIndex]!);
            }
        }

        return liveTables;
    }

    private async Task PersistOrDeleteAsync(
        KustoConfig config,
        DatabaseSchemaCacheEntry entry,
        CancellationToken cancellationToken)
    {
        if (GetSchemaTableNames(entry).Count == 0)
        {
            await _offlineTableDataStore.DeleteEntryAsync(config, entry.ClusterUrl, entry.DatabaseName, cancellationToken);
            return;
        }

        await _offlineTableDataStore.WriteEntryAsync(config, entry, cancellationToken, legacyNotesMigrated: true);
    }

    private static TabularData BuildNotesTable(IEnumerable<(int Id, string Note)> notes)
    {
        var rows = new List<IReadOnlyList<string?>>();
        foreach (var note in notes)
        {
            rows.Add([note.Id.ToString(CultureInfo.InvariantCulture), note.Note]);
        }

        return new TabularData(
            ["Id", "Note"],
            rows);
    }

    private static HashSet<string> GetSchemaTableNames(DatabaseSchemaCacheEntry entry)
    {
        return new HashSet<string>(
            DatabaseSchemaJson.GetTableNames(entry.SchemaJson, entry.DatabaseName),
            StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsTableScope(NoteScopeEntry entry) => entry.Table is not null;

    private static void EnsurePositiveId(int value, string optionName)
    {
        if (value <= 0)
        {
            throw new UserFacingException($"The {optionName} value must be a positive integer.");
        }
    }
}
