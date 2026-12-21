using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Kusto.Cli;

/// <summary>
/// One queued usage event (schema v1). Only these fields exist, so a queue file can't carry anything else to
/// the sender; values are validated again before sending.
/// </summary>
internal sealed partial class QueuedUsageEvent
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; }

    public Guid EventId { get; set; }

    public DateTimeOffset Timestamp { get; set; }

    public Guid TrackingId { get; set; }

    public Guid SessionId { get; set; }

    public string? AppVersion { get; set; }

    public string? AppChannel { get; set; }

    public string? OsType { get; set; }

    public string? OsVersion { get; set; }

    public string? OsArchitecture { get; set; }

    public string? ProcessArchitecture { get; set; }

    public string? CommandName { get; set; }

    public string? CommandOutcome { get; set; }

    public string? AgentName { get; set; }

    public bool? MicrosoftInternal { get; set; }

    internal bool IsValid(DateTimeOffset now)
        => SchemaVersion == CurrentSchemaVersion
            && EventId != Guid.Empty
            && TrackingId != Guid.Empty
            && SessionId != Guid.Empty
            && Timestamp <= now + TimeSpan.FromMinutes(5)
            && now - Timestamp <= TelemetryQueue.MaxEventAge
            && Matches(AppVersionPattern(), AppVersion)
            && AppChannel is "stable" or "prerelease" or "dev" or "unknown"
            && OsType is "windows" or "linux" or "macos" or "other"
            && Matches(OsVersionPattern(), OsVersion)
            && Matches(ArchitecturePattern(), OsArchitecture)
            && Matches(ArchitecturePattern(), ProcessArchitecture)
            && Matches(CommandNamePattern(), CommandName)
            && CommandOutcome is not null && CommandOutcomes.All.Contains(CommandOutcome)
            && Matches(AgentNamePattern(), AgentName);

    private static bool Matches(Regex pattern, string? value) => value is not null && pattern.IsMatch(value);

    [GeneratedRegex(@"^[0-9A-Za-z.\-]{1,64}\z")]
    private static partial Regex AppVersionPattern();

    [GeneratedRegex(@"^[0-9.]{1,32}\z")]
    private static partial Regex OsVersionPattern();

    [GeneratedRegex(@"^[a-z0-9]{1,16}\z")]
    private static partial Regex ArchitecturePattern();

    [GeneratedRegex(@"^[a-z][a-z0-9_\-]{0,39}( [a-z][a-z0-9_\-]{0,39}){0,5}\z")]
    private static partial Regex CommandNamePattern();

    [GeneratedRegex(@"^[a-z0-9_\-]{1,40}(, [a-z0-9_\-]{1,40}){0,9}\z")]
    private static partial Regex AgentNamePattern();
}

internal readonly record struct PendingUsageEvent(string Path, QueuedUsageEvent Event);

/// <summary>
/// The on-disk usage-event queue under <c>&lt;app home&gt;/telemetry</c>: one JSON file per event in
/// <c>pending/</c>, the <c>last-send</c> throttle timestamp, and the <c>send.lock</c> file held by the single
/// active sender. Commands only ever write here; <c>kusto _telemetry send</c> forwards and deletes events.
/// </summary>
internal sealed class TelemetryQueue(string directory, TimeProvider clock, ILogger logger)
{
    public const int MaxPendingEvents = 1000;

    /// <summary>How many of the oldest queued events a full queue drops to make room for new ones.</summary>
    public const int EvictionBatchSize = 100;

    /// <summary>Application Insights rejects events older than 48 hours, so older queued events are dropped.</summary>
    public static readonly TimeSpan MaxEventAge = TimeSpan.FromHours(47);

    public string Directory { get; } = directory;

    public string PendingDirectory => Path.Combine(Directory, "pending");

    public string LastSendPath => Path.Combine(Directory, "last-send");

    public string LockPath => Path.Combine(Directory, "send.lock");

    public bool TryEnqueue(QueuedUsageEvent usageEvent)
    {
        try
        {
            var pending = GetPendingFiles();
            if (pending.Count >= MaxPendingEvents && !TryEvictOldest(pending))
            {
                logger.LogDebug("The telemetry queue is full; the usage event was not recorded.");
                return false;
            }

            var fileName = $"{usageEvent.Timestamp.UtcDateTime:yyyyMMdd'T'HHmmssfffffff'Z'}-{usageEvent.EventId:N}.json";
            return TelemetryFiles.TryWriteAtomically(
                Path.Combine(PendingDirectory, fileName),
                JsonSerializer.Serialize(usageEvent, KustoJsonSerializerContext.Default.QueuedUsageEvent),
                logger);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Could not queue the usage event.");
            return false;
        }
    }

    /// <summary>
    /// Deletes the oldest pending events (file names start with the event's UTC timestamp) so the queue drops to
    /// <see cref="EvictionBatchSize"/> below <see cref="MaxPendingEvents"/>. Returns true when there's room.
    /// </summary>
    private bool TryEvictOldest(IReadOnlyList<string> pending)
    {
        var evicted = 0;
        foreach (var path in pending.Take(pending.Count - MaxPendingEvents + EvictionBatchSize))
        {
            if (TelemetryFiles.TryDelete(path, logger))
            {
                evicted++;
            }
        }

        logger.LogDebug("The telemetry queue is full; dropped the {Count} oldest usage events.", evicted);
        return pending.Count - evicted < MaxPendingEvents;
    }

    /// <summary>Pending event files, oldest first.</summary>
    public IReadOnlyList<string> GetPendingFiles(int max = int.MaxValue)
    {
        try
        {
            var files = System.IO.Directory.EnumerateFiles(PendingDirectory, "*.json")
                .Where(path => path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                .ToList();
            files.Sort(StringComparer.Ordinal);
            return files.Count > max ? files[..max] : files;
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Could not list queued usage events.");
            return [];
        }
    }

    public bool HasPending() => GetPendingFiles(1).Count > 0;

    /// <summary>
    /// Reads up to <paramref name="max"/> pending events, oldest first. Files that are malformed, use an unknown
    /// schema, hold invalid values, or are too old to ingest are deleted and counted in <paramref name="dropped"/>.
    /// </summary>
    public IReadOnlyList<PendingUsageEvent> ReadPending(int max, out int dropped)
    {
        dropped = 0;
        var now = clock.GetUtcNow();
        var events = new List<PendingUsageEvent>();
        foreach (var path in GetPendingFiles(max))
        {
            QueuedUsageEvent? usageEvent;
            try
            {
                usageEvent = JsonSerializer.Deserialize(File.ReadAllText(path), KustoJsonSerializerContext.Default.QueuedUsageEvent);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                continue;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogDebug(ex, "Could not read queued usage event {Path}.", path);
                continue;
            }
            catch (JsonException)
            {
                usageEvent = null;
            }

            if (usageEvent is null || !usageEvent.IsValid(now))
            {
                dropped++;
                TelemetryFiles.TryDelete(path, logger);
                continue;
            }

            events.Add(new PendingUsageEvent(path, usageEvent));
        }

        return events;
    }

    public void Delete(IEnumerable<PendingUsageEvent> events)
    {
        foreach (var pending in events)
        {
            TelemetryFiles.TryDelete(pending.Path, logger);
        }
    }

    public void Purge()
    {
        try
        {
            if (System.IO.Directory.Exists(PendingDirectory))
            {
                System.IO.Directory.Delete(PendingDirectory, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Could not delete queued usage events.");
        }
    }

    public DateTimeOffset? GetLastSendAttempt()
    {
        try
        {
            return File.Exists(LastSendPath)
                ? new DateTimeOffset(File.GetLastWriteTimeUtc(LastSendPath), TimeSpan.Zero)
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Could not read the last telemetry send time.");
            return null;
        }
    }

    /// <summary>True when no send was attempted within <paramref name="interval"/> (or the recorded time is in the future).</summary>
    public bool IsSendDue(TimeSpan interval)
    {
        var lastAttempt = GetLastSendAttempt();
        var now = clock.GetUtcNow();
        return lastAttempt is not { } last || last > now || now - last >= interval;
    }

    /// <summary>Records a send attempt now. Called under the send lock before contacting the network.</summary>
    public bool TouchLastSend()
    {
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            File.WriteAllText(LastSendPath, string.Empty);
            File.SetLastWriteTimeUtc(LastSendPath, clock.GetUtcNow().UtcDateTime);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Could not record the telemetry send time.");
            return false;
        }
    }

    /// <summary>
    /// Takes the exclusive sender lock, or returns null when another sender holds it. The OS releases the lock
    /// when the process exits, so a crashed sender never blocks later sends.
    /// </summary>
    public FileStream? TryAcquireSendLock()
    {
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            // Keep the lock file in place: unlinking it can let Unix senders lock different inodes.
            return new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "The telemetry sender is busy or its lock is inaccessible.");
            return null;
        }
    }
}
