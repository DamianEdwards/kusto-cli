using Microsoft.Extensions.Logging;

namespace Kusto.Cli;

public sealed class TableSchemaProvider(
    IKustoService kustoService,
    OfflineTableDataStore offlineTableDataStore,
    INotesStore notesStore,
    SchemaCacheSettingsResolver settingsResolver,
    ILogger<TableSchemaProvider> logger,
    TimeProvider? timeProvider = null) : ITableSchemaProvider
{
    private readonly IKustoService _kustoService = kustoService;
    private readonly OfflineTableDataStore _offlineTableDataStore = offlineTableDataStore;
    private readonly INotesStore _notesStore = notesStore;
    private readonly SchemaCacheSettingsResolver _settingsResolver = settingsResolver;
    private readonly ILogger<TableSchemaProvider> _logger = logger;
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public async Task<TableSchemaDetails> GetTableSchemaDetailsAsync(
        KustoConfig config,
        ResolvedCluster cluster,
        string database,
        string tableName,
        bool refreshOfflineData,
        CancellationToken cancellationToken)
    {
        var normalizedClusterUrl = ClusterUtilities.NormalizeClusterUrl(cluster.Url);
        var settings = _settingsResolver.Resolve(config, normalizedClusterUrl, database);

        // Migrate legacy notes in the cache before any cache write. If that can't complete (for example a read-only
        // notes location), show the notes read-only and keep them in any rewritten cache entry.
        NotesDocument notesDocument;
        var legacyNotesMigrated = true;
        try
        {
            notesDocument = await _notesStore.EnsureMigratedAsync(config, cancellationToken);
        }
        catch (UserFacingException ex)
        {
            _logger.LogWarning(ex, "Legacy table notes couldn't be migrated; keeping them in the schema cache.");
            legacyNotesMigrated = false;
            notesDocument = await _notesStore.ReadAsync(config, cancellationToken);
        }
        var tableNotes = GetTableNotes(notesDocument, normalizedClusterUrl, database, tableName);
        var existingEntry = await _offlineTableDataStore.TryReadEntryAsync(config, normalizedClusterUrl, database, cancellationToken);

        DatabaseSchemaCacheEntry? schemaEntry = existingEntry;
        string schemaJson;
        using var activity = KustoInstrumentation.ActivitySource.StartActivity("kusto schema lookup");
        string cacheResult;

        if (refreshOfflineData)
        {
            cacheResult = "refresh";
            schemaEntry = await FetchDatabaseSchemaEntryAsync(cluster, normalizedClusterUrl, database, existingEntry, cancellationToken);
            await _offlineTableDataStore.WriteEntryAsync(config, schemaEntry, cancellationToken, legacyNotesMigrated);
            schemaJson = schemaEntry.SchemaJson;
        }
        else if (settings.Enabled)
        {
            if (HasSchema(existingEntry))
            {
                if (!IsExpired(existingEntry!, settings.Ttl))
                {
                    cacheResult = "hit";
                    schemaJson = existingEntry!.SchemaJson;
                }
                else
                {
                    cacheResult = "expired";
                    schemaEntry = await RefreshCacheEntryAsync(existingEntry!, cluster, normalizedClusterUrl, database, cancellationToken);
                    await _offlineTableDataStore.WriteEntryAsync(config, schemaEntry, cancellationToken, legacyNotesMigrated);
                    schemaJson = schemaEntry.SchemaJson;
                }
            }
            else
            {
                cacheResult = "miss";
                schemaEntry = await FetchDatabaseSchemaEntryAsync(cluster, normalizedClusterUrl, database, existingEntry, cancellationToken);
                await _offlineTableDataStore.WriteEntryAsync(config, schemaEntry, cancellationToken, legacyNotesMigrated);
                schemaJson = schemaEntry.SchemaJson;
            }
        }
        else
        {
            cacheResult = "disabled";
            schemaJson = await FetchDatabaseSchemaJsonAsync(cluster, database, cancellationToken);
        }

        activity?.SetTag("kusto.schema_cache.result", cacheResult);
        KustoInstrumentation.SchemaCacheLookups.Add(1, new KeyValuePair<string, object?>("kusto.schema_cache.result", cacheResult));

        try
        {
            return DatabaseSchemaJson.BuildTableSchemaDetails(schemaJson, database, tableName, tableNotes);
        }
        catch (UserFacingException ex) when (!refreshOfflineData && settings.Enabled && HasSchema(existingEntry))
        {
            _logger.LogDebug(ex, "Refreshing cached schema for {ClusterUrl}/{Database} after a cache lookup miss.", normalizedClusterUrl, database);
            schemaEntry = await FetchDatabaseSchemaEntryAsync(cluster, normalizedClusterUrl, database, existingEntry, cancellationToken);
            await _offlineTableDataStore.WriteEntryAsync(config, schemaEntry, cancellationToken, legacyNotesMigrated);
            return DatabaseSchemaJson.BuildTableSchemaDetails(schemaEntry.SchemaJson, database, tableName, tableNotes);
        }
    }

    private async Task<DatabaseSchemaCacheEntry> RefreshCacheEntryAsync(
        DatabaseSchemaCacheEntry cacheEntry,
        ResolvedCluster cluster,
        string clusterUrl,
        string database,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(cacheEntry.SchemaVersion))
        {
            var refreshedEntry = await TryFetchDatabaseSchemaIfUpdatedAsync(cluster, clusterUrl, database, cacheEntry, cancellationToken);
            if (refreshedEntry is null)
            {
                cacheEntry.CachedAtUtc = _timeProvider.GetUtcNow();
                return cacheEntry;
            }

            return refreshedEntry;
        }

        return await FetchDatabaseSchemaEntryAsync(cluster, clusterUrl, database, cacheEntry, cancellationToken);
    }

    private async Task<DatabaseSchemaCacheEntry> FetchDatabaseSchemaEntryAsync(
        ResolvedCluster cluster,
        string clusterUrl,
        string database,
        DatabaseSchemaCacheEntry? existingEntry,
        CancellationToken cancellationToken)
    {
        var schemaJson = await FetchDatabaseSchemaJsonAsync(cluster, database, cancellationToken);
        return CreateCacheEntry(clusterUrl, database, schemaJson);
    }

    private async Task<DatabaseSchemaCacheEntry?> TryFetchDatabaseSchemaIfUpdatedAsync(
        ResolvedCluster cluster,
        string clusterUrl,
        string database,
        DatabaseSchemaCacheEntry existingEntry,
        CancellationToken cancellationToken)
    {
        var result = await _kustoService.ExecuteManagementCommandAsync(
            cluster,
            database,
            BuildShowDatabaseSchemaCommand(database, existingEntry.SchemaVersion),
            null,
            cancellationToken);

        if (result.Rows.Count == 0)
        {
            return null;
        }

        return CreateCacheEntry(
            clusterUrl,
            database,
            DatabaseSchemaJson.ExtractSchemaJson(result));
    }

    private async Task<string> FetchDatabaseSchemaJsonAsync(
        ResolvedCluster cluster,
        string database,
        CancellationToken cancellationToken)
    {
        var result = await _kustoService.ExecuteManagementCommandAsync(
            cluster,
            database,
            BuildShowDatabaseSchemaCommand(database, null),
            null,
            cancellationToken);

        return DatabaseSchemaJson.ExtractSchemaJson(result);
    }

    private DatabaseSchemaCacheEntry CreateCacheEntry(
        string clusterUrl,
        string database,
        string schemaJson)
    {
        return new DatabaseSchemaCacheEntry
        {
            CacheFormatVersion = 1,
            ClusterUrl = clusterUrl,
            DatabaseName = database,
            CachedAtUtc = _timeProvider.GetUtcNow(),
            SchemaVersion = DatabaseSchemaJson.ExtractDatabaseSchemaVersion(schemaJson, database),
            SchemaJson = schemaJson
        };
    }

    private static string BuildShowDatabaseSchemaCommand(string database, string? schemaVersion)
    {
        var escapedDatabase = KustoCommandText.EscapeSingleQuotedLiteral(database);
        if (string.IsNullOrWhiteSpace(schemaVersion))
        {
            return $".show database ['{escapedDatabase}'] schema as json";
        }

        var escapedSchemaVersion = KustoCommandText.EscapeDoubleQuotedLiteral(schemaVersion);
        return $".show database ['{escapedDatabase}'] schema if_later_than \"{escapedSchemaVersion}\" as json";
    }

    private static IReadOnlyList<string>? GetTableNotes(NotesDocument notesDocument, string clusterUrl, string database, string tableName)
    {
        var notes = notesDocument.GetNotes(NoteScope.ForTable(clusterUrl, database, tableName));
        return notes.Count == 0 ? null : [.. notes.Select(note => note.Text)];
    }

    private bool IsExpired(DatabaseSchemaCacheEntry cacheEntry, TimeSpan ttl)
    {
        return _timeProvider.GetUtcNow() - cacheEntry.CachedAtUtc >= ttl;
    }

    private bool HasSchema(DatabaseSchemaCacheEntry? cacheEntry)
    {
        if (cacheEntry is null || string.IsNullOrWhiteSpace(cacheEntry.SchemaJson))
        {
            return false;
        }

        try
        {
            return DatabaseSchemaJson.GetTableNames(cacheEntry.SchemaJson, cacheEntry.DatabaseName).Count > 0;
        }
        catch (UserFacingException ex)
        {
            _logger.LogDebug(ex, "Ignoring unreadable cached schema for {ClusterUrl}/{Database}.", cacheEntry.ClusterUrl, cacheEntry.DatabaseName);
            return false;
        }
    }
}
