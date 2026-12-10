using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Kusto.Cli;

/// <summary>Well-known hint identifiers and their throttle windows.</summary>
public static class HintIds
{
    public const string NotesAvailable = "notes-available";
    public const string SaveNotes = "save-notes";
    public const string Context = "context";
    public const string SaveDashboard = "save-dashboard";
    public const string TestDashboardQueries = "dashboard-test-queries";

    public static readonly TimeSpan NotesAvailableThrottle = TimeSpan.FromHours(4);
    public static readonly TimeSpan SaveNotesThrottle = TimeSpan.FromHours(24);
    public static readonly TimeSpan ContextThrottle = TimeSpan.FromHours(12);
    public static readonly TimeSpan SaveDashboardThrottle = TimeSpan.FromHours(24);
    public static readonly TimeSpan TestDashboardQueriesThrottle = TimeSpan.FromHours(12);
}

/// <summary>
/// A hint a command handler wants shown on stderr after a successful command.
/// </summary>
/// <param name="Id">Hint kind (see <see cref="HintIds"/>).</param>
/// <param name="ScopeKey">Optional throttle scope (for example a normalized cluster URL + database). Null means global.</param>
/// <param name="Text">Hint text, without the <c>kusto hint: </c> prefix.</param>
/// <param name="Throttle">Minimum time between showings of the same (<paramref name="Id"/>, <paramref name="ScopeKey"/>).</param>
public sealed record CliHint(string Id, string? ScopeKey, string Text, TimeSpan Throttle)
{
    /// <summary>
    /// Optional extra local-state condition evaluated at emission time, e.g. the <c>context</c> hint
    /// only applies when <c>kusto context</c> hasn't run recently.
    /// </summary>
    public Func<HintState, DateTimeOffset, bool>? ShouldShow { get; init; }

    internal string ThrottleKey => string.IsNullOrEmpty(ScopeKey) ? Id : $"{Id}|{ScopeKey}";
}

/// <summary>
/// Collects hints during a command. <see cref="CliRunner"/> emits them to stderr on success.
/// </summary>
public sealed class HintCollector(DetectedAgent? agent)
{
    private readonly List<CliHint> _hints = [];

    /// <summary>The detected AI agent, if any. Changes hint wording only; hints are shown to humans too.</summary>
    public DetectedAgent? Agent { get; } = agent;

    public bool IsAgent => Agent is not null;

    public IReadOnlyList<CliHint> Hints => _hints;

    /// <summary>True when the command recorded a <c>kusto context</c> run (persisted to hint state on success).</summary>
    public bool ContextRunRecorded { get; private set; }

    public void Add(CliHint hint)
    {
        ArgumentNullException.ThrowIfNull(hint);
        _hints.Add(hint);
    }

    public void RecordContextRun() => ContextRunRecorded = true;

    private readonly HashSet<NoteScope> _notesSeen = [];

    /// <summary>Note scopes the command printed or wrote; persisted to hint state on success.</summary>
    public IReadOnlyCollection<NoteScope> NotesSeen => _notesSeen;

    public void RecordNotesSeen(IEnumerable<NoteScope>? scopes)
    {
        foreach (var scope in scopes ?? [])
        {
            _notesSeen.Add(scope);
        }
    }

    /// <summary>True when the command opted out of the <c>context</c> hint (for example <c>kusto notes</c>).</summary>
    public bool ContextHintSuppressed { get; private set; }

    public void SuppressContextHint() => ContextHintSuppressed = true;
}

public sealed class HintState
{
    public DateTimeOffset? LastContextRunUtc { get; set; }

    /// <summary>Last-shown timestamps keyed by <c>&lt;hintId&gt;|&lt;scopeKey&gt;</c> (or <c>&lt;hintId&gt;</c> for global hints).</summary>
    public Dictionary<string, DateTimeOffset> Shown { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// When notes for a scope were last read (<c>notes show/list</c>, focused <c>context</c>) or written (<c>notes add</c>),
    /// keyed by <see cref="GetNotesScopeKey"/>. <c>notes-available</c> skips these scopes for its throttle window.
    /// </summary>
    public Dictionary<string, DateTimeOffset> NotesSeen { get; set; } = new(StringComparer.Ordinal);

    public static string GetNotesScopeKey(NoteScope scope)
        => scope.Kind == NoteScopeKind.Global
            ? "global"
            : string.Join('|', scope.ClusterUrl!.ToLowerInvariant(), scope.Database?.ToLowerInvariant() ?? string.Empty, scope.Table?.ToLowerInvariant() ?? string.Empty);
}

/// <summary>
/// Resolves whether hints are enabled: <c>KUSTO_HINTS</c> env var wins over <c>"hints"</c> in config; default on.
/// </summary>
public static class HintSettings
{
    public const string EnvironmentVariable = "KUSTO_HINTS";

    public static bool IsEnabled(string? environmentValue, string? configValue)
        => TryParse(environmentValue) ?? TryParse(configValue) ?? true;

    internal static bool? TryParse(string? value)
    {
        return value?.Trim().ToLowerInvariant() switch
        {
            "on" or "true" or "1" => true,
            "off" or "false" or "0" => false,
            _ => null
        };
    }
}

/// <summary>
/// Best-effort persistence for hint throttling (<c>&lt;app home&gt;/hint-state.json</c>).
/// No locking: last writer wins, and all I/O errors are ignored.
/// </summary>
internal sealed class HintStateStore(string path, ILogger logger)
{
    internal static readonly TimeSpan RetentionPeriod = TimeSpan.FromDays(30);

    public string Path { get; } = path;

    public HintState Read()
    {
        try
        {
            using var stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var state = JsonSerializer.Deserialize(stream, KustoJsonSerializerContext.Default.HintState);
            if (state is not null)
            {
                state.Shown = state.Shown is null
                    ? new(StringComparer.Ordinal)
                    : new(state.Shown, StringComparer.Ordinal);
                state.NotesSeen = state.NotesSeen is null
                    ? new(StringComparer.Ordinal)
                    : new(state.NotesSeen, StringComparer.Ordinal);
                return state;
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogDebug(ex, "Could not read hint state from {Path}", Path);
        }

        return new HintState();
    }

    public void Write(HintState state, DateTimeOffset now)
    {
        Prune(state, now);
        var temporaryPath = Path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(state, KustoJsonSerializerContext.Default.HintState));
            File.Move(temporaryPath, Path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Could not write hint state to {Path}", Path);
        }
        finally
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogDebug(ex, "Could not remove temporary hint state file");
            }
        }
    }

    internal static void Prune(HintState state, DateTimeOffset now)
    {
        var cutoff = now - RetentionPeriod;
        foreach (var key in state.Shown.Where(pair => pair.Value < cutoff).Select(pair => pair.Key).ToList())
        {
            state.Shown.Remove(key);
        }

        // Seen scopes only matter within the notes-available throttle window.
        var seenCutoff = now - HintIds.NotesAvailableThrottle;
        foreach (var key in state.NotesSeen.Where(pair => pair.Value < seenCutoff).Select(pair => pair.Key).ToList())
        {
            state.NotesSeen.Remove(key);
        }

        if (state.LastContextRunUtc < cutoff)
        {
            state.LastContextRunUtc = null;
        }
    }
}

/// <summary>
/// Applies the hint settings and throttling, and writes collected hints to stderr.
/// </summary>
internal sealed class HintEmitter(
    HintStateStore stateStore,
    TimeProvider timeProvider,
    Func<string, string?> getEnvironmentVariable,
    ILogger logger)
{
    public const int MaxHintsPerInvocation = 2;
    public const string Prefix = "kusto hint: ";

    public static HintEmitter CreateDefault(ILogger logger)
        => new(
            new HintStateStore(AppPaths.GetHintStatePath(), logger),
            TimeProvider.System,
            Environment.GetEnvironmentVariable,
            logger);

    /// <summary>
    /// Returns a predicate for note scopes read or written within the <c>notes-available</c> throttle window.
    /// Reads hint state once; failures yield an empty set.
    /// </summary>
    public Func<NoteScope, bool> GetRecentlySeenNotesFilter()
    {
        var now = timeProvider.GetUtcNow();
        var recent = stateStore.Read().NotesSeen
            .Where(pair => pair.Value <= now && now - pair.Value < HintIds.NotesAvailableThrottle)
            .Select(pair => pair.Key)
            .ToHashSet(StringComparer.Ordinal);
        return scope => recent.Contains(HintState.GetNotesScopeKey(scope));
    }

    public async Task EmitAsync(
        HintCollector collector,
        IConfigStore configStore,
        TextWriter stderr,
        bool useAnsi,
        CancellationToken cancellationToken)
    {
        if (collector.Hints.Count == 0 && !collector.ContextRunRecorded && collector.NotesSeen.Count == 0)
        {
            return;
        }

        var now = timeProvider.GetUtcNow();
        var state = stateStore.Read();
        var stateChanged = false;

        if (collector.ContextRunRecorded)
        {
            state.LastContextRunUtc = now;
            stateChanged = true;
        }

        foreach (var scope in collector.NotesSeen)
        {
            state.NotesSeen[HintState.GetNotesScopeKey(scope)] = now;
            stateChanged = true;
        }

        if (collector.Hints.Count > 0 && await IsEnabledAsync(configStore, cancellationToken))
        {
            var emitted = 0;
            var seenKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var hint in collector.Hints)
            {
                if (emitted >= MaxHintsPerInvocation)
                {
                    break;
                }

                var key = hint.ThrottleKey;
                if (!seenKeys.Add(key) || string.IsNullOrWhiteSpace(hint.Text))
                {
                    continue;
                }

                if (state.Shown.TryGetValue(key, out var lastShown)
                    && lastShown <= now
                    && now - lastShown < hint.Throttle)
                {
                    continue;
                }

                if (hint.ShouldShow is not null && !hint.ShouldShow(state, now))
                {
                    continue;
                }

                stderr.WriteLine(ConsoleStyle.ColorizeWarning(Prefix + hint.Text, useAnsi));
                state.Shown[key] = now;
                stateChanged = true;
                emitted++;
            }
        }

        if (stateChanged)
        {
            stateStore.Write(state, now);
        }
    }

    private async Task<bool> IsEnabledAsync(IConfigStore configStore, CancellationToken cancellationToken)
    {
        var environmentSetting = HintSettings.TryParse(getEnvironmentVariable(HintSettings.EnvironmentVariable));
        if (environmentSetting is { } fromEnvironment)
        {
            return fromEnvironment;
        }

        try
        {
            var config = await configStore.LoadAsync(cancellationToken);
            return HintSettings.IsEnabled(null, config.Hints);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Could not read hint settings from config; using default");
            return true;
        }
    }
}
