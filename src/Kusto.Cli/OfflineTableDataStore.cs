using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Kusto.Cli;

public sealed class OfflineTableDataStore(
    SchemaCacheSettingsResolver settingsResolver,
    ILogger<OfflineTableDataStore> logger)
{
    private const int CacheFormatVersion = 1;

    private readonly SchemaCacheSettingsResolver _settingsResolver = settingsResolver;
    private readonly ILogger<OfflineTableDataStore> _logger = logger;

    /// <summary>The active cache directory (config and environment applied), as a full path.</summary>
    public string ResolveCacheDirectory(KustoConfig config) => _settingsResolver.ResolveCacheDirectory(config);

    /// <summary>The platform default cache directory, or null when it can't be determined.</summary>
    public string? TryResolveDefaultCacheDirectory()
    {
        try
        {
            return _settingsResolver.ResolveDefaultCacheDirectoryPath();
        }
        catch (Exception ex) when (ex is UserFacingException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    public async Task<DatabaseSchemaCacheEntry?> TryReadEntryAsync(
        KustoConfig config,
        string clusterUrl,
        string database,
        CancellationToken cancellationToken)
    {
        var normalizedClusterUrl = ClusterUtilities.NormalizeClusterUrl(clusterUrl);
        var cacheDirectory = _settingsResolver.ResolveCacheDirectory(config);
        var cachePath = BuildCachePath(cacheDirectory, normalizedClusterUrl, database);
        return await TryReadEntryFromPathAsync(cachePath, cancellationToken);
    }

    public async Task<IReadOnlyList<DatabaseSchemaCacheEntry>> ReadAllEntriesAsync(
        KustoConfig config,
        CancellationToken cancellationToken)
    {
        var cacheDirectory = _settingsResolver.ResolveCacheDirectory(config);
        if (!Directory.Exists(cacheDirectory))
        {
            return [];
        }

        var entries = new List<DatabaseSchemaCacheEntry>();
        foreach (var path in Directory.EnumerateFiles(cacheDirectory, "*.json", SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = await TryReadEntryFromPathAsync(path, cancellationToken);
            if (entry is not null)
            {
                entries.Add(entry);
            }
        }

        return entries;
    }

    /// <summary>
    /// Whether any cache entry still holds legacy table notes. Files without the property name are skipped without
    /// being deserialized, so this stays cheap for large schema caches. Unreadable caches count as having none.
    /// </summary>
    public async Task<bool> HasLegacyTableNotesAsync(KustoConfig config, CancellationToken cancellationToken)
    {
        try
        {
            var cacheDirectory = _settingsResolver.ResolveCacheDirectory(config);
            if (!Directory.Exists(cacheDirectory))
            {
                return false;
            }

            foreach (var path in Directory.EnumerateFiles(cacheDirectory, "*.json", SearchOption.TopDirectoryOnly))
            {
                cancellationToken.ThrowIfCancellationRequested();
                byte[] bytes;
                try
                {
                    bytes = await File.ReadAllBytesAsync(path, cancellationToken);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogDebug(ex, "Ignoring unreadable offline table data entry at {CachePath}.", path);
                    continue;
                }

                // Matches "tableNotes" and "TableNotes"; deserialize only the files that might hold notes.
                if (bytes.AsSpan().IndexOf("ableNotes\""u8) >= 0 &&
                    await TryReadEntryFromPathAsync(path, cancellationToken) is { TableNotes.Count: > 0 })
                {
                    return true;
                }
            }

            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or UserFacingException)
        {
            _logger.LogDebug(ex, "Could not check the schema cache for legacy table notes.");
            return false;
        }
    }

    /// <summary>
    /// Writes a cache entry. Legacy table notes are dropped only when <paramref name="legacyNotesMigrated"/> says the
    /// caller confirmed they're in the notes store (<see cref="INotesStore.EnsureMigratedAsync"/>); otherwise notes
    /// on the entry, or already on disk for it, are kept so a rewrite can never lose them.
    /// </summary>
    public async Task WriteEntryAsync(
        KustoConfig config,
        DatabaseSchemaCacheEntry cacheEntry,
        CancellationToken cancellationToken,
        bool legacyNotesMigrated = false)
    {
        var normalizedClusterUrl = ClusterUtilities.NormalizeClusterUrl(cacheEntry.ClusterUrl);
        var cacheDirectory = _settingsResolver.ResolveCacheDirectory(config);
        var cachePath = BuildCachePath(cacheDirectory, normalizedClusterUrl, cacheEntry.DatabaseName);
        var directory = Path.GetDirectoryName(cachePath);
        if (string.IsNullOrWhiteSpace(directory))
        {
            return;
        }

        cacheEntry.CacheFormatVersion = CacheFormatVersion;
        cacheEntry.ClusterUrl = normalizedClusterUrl;
        cacheEntry.DatabaseName = cacheEntry.DatabaseName.Trim();
        if (legacyNotesMigrated)
        {
            cacheEntry.TableNotes = null;
        }
        else
        {
            var notes = OfflineTableDataStore.NormalizeLegacyNotes(cacheEntry.TableNotes);
            if (notes.Count == 0 && await TryReadEntryFromPathAsync(cachePath, cancellationToken) is { TableNotes.Count: > 0 } existing)
            {
                notes = existing.TableNotes;
            }

            cacheEntry.TableNotes = notes.Count == 0 ? null : notes;
        }

        var temporaryPath = Path.Combine(directory, $"{Path.GetFileName(cachePath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            Directory.CreateDirectory(directory);
            await using (var stream = File.Create(temporaryPath))
            {
                await JsonSerializer.SerializeAsync(
                    stream,
                    cacheEntry,
                    KustoJsonSerializerContext.Default.DatabaseSchemaCacheEntry,
                    cancellationToken);
            }

            File.Move(temporaryPath, cachePath, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Failed to write offline table data entry to {CachePath}.", cachePath);
        }
        finally
        {
            TryDeleteTemporaryFile(temporaryPath);
        }
    }

    public Task DeleteEntryAsync(
        KustoConfig config,
        string clusterUrl,
        string database,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var normalizedClusterUrl = ClusterUtilities.NormalizeClusterUrl(clusterUrl);
        var cacheDirectory = _settingsResolver.ResolveCacheDirectory(config);
        var cachePath = BuildCachePath(cacheDirectory, normalizedClusterUrl, database);

        try
        {
            if (File.Exists(cachePath))
            {
                File.Delete(cachePath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Failed to delete offline table data entry at {CachePath}.", cachePath);
        }

        return Task.CompletedTask;
    }

    private async Task<DatabaseSchemaCacheEntry?> TryReadEntryFromPathAsync(string cachePath, CancellationToken cancellationToken)
    {
        if (!File.Exists(cachePath))
        {
            return null;
        }

        try
        {
            await using var stream = File.OpenRead(cachePath);
            var cacheEntry = await JsonSerializer.DeserializeAsync(
                stream,
                KustoJsonSerializerContext.Default.DatabaseSchemaCacheEntry,
                cancellationToken);

            if (cacheEntry is null ||
                cacheEntry.CacheFormatVersion != CacheFormatVersion ||
                string.IsNullOrWhiteSpace(cacheEntry.ClusterUrl) ||
                string.IsNullOrWhiteSpace(cacheEntry.DatabaseName))
            {
                return null;
            }

            cacheEntry.ClusterUrl = ClusterUtilities.NormalizeClusterUrl(cacheEntry.ClusterUrl);
            cacheEntry.DatabaseName = cacheEntry.DatabaseName.Trim();
            cacheEntry.TableNotes = NormalizeLegacyNotes(cacheEntry.TableNotes);
            return cacheEntry;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or UserFacingException)
        {
            _logger.LogWarning(ex, "Ignoring unreadable offline table data entry at {CachePath}.", cachePath);
            return null;
        }
    }

    internal static Dictionary<string, List<string>> NormalizeLegacyNotes(Dictionary<string, List<string>>? tableNotes)
    {
        var normalized = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (tableNotes is null)
        {
            return normalized;
        }

        foreach (var pair in tableNotes)
        {
            if (string.IsNullOrWhiteSpace(pair.Key))
            {
                continue;
            }

            var notes = pair.Value?
                .Where(note => !string.IsNullOrWhiteSpace(note))
                .Select(note => note.Trim())
                .ToList();

            if (notes is { Count: > 0 })
            {
                normalized[pair.Key.Trim()] = notes;
            }
        }

        return normalized;
    }

    private static string BuildCachePath(string cacheDirectory, string clusterUrl, string database)
    {
        var keyBytes = Encoding.UTF8.GetBytes($"database-schema:v{CacheFormatVersion}:{clusterUrl.ToLowerInvariant()}|{database.ToLowerInvariant()}");
        var hash = Convert.ToHexString(SHA256.HashData(keyBytes)).ToLowerInvariant();
        return Path.Combine(cacheDirectory, $"{hash}.json");
    }

    private void TryDeleteTemporaryFile(string temporaryPath)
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
            _logger.LogDebug(ex, "Failed to clean up temporary offline table data file {TemporaryPath}.", temporaryPath);
        }
    }
}
