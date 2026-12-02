using System.Globalization;
using System.Text.RegularExpressions;
using Kusto.Language;
using Microsoft.Extensions.Logging;

namespace Kusto.Cli;

/// <summary>
/// Builds the <c>notes-available</c>, <c>save-notes</c>, and <c>context</c> stderr hints from local
/// state only (config and the notes store). Agent detection only changes wording.
/// </summary>
internal static class NoteHints
{
    private const int MaxTableCommands = 3;
    private const int MaxListedTableNames = 3;
    private const string AgentPrefix = "AI agents: ";

    /// <summary>
    /// Reads the notes store (unless <paramref name="document"/> is supplied) and adds database-level
    /// hints. Never throws for non-cancellation failures: hints are advisory.
    /// </summary>
    /// <param name="tables">Table names to consider for table-scope notes; <see langword="null"/> considers every noted table in the database.</param>
    /// <param name="surfacedScopes">Scopes whose notes the command already prints or points to on stdout.</param>
    /// <param name="suggestSaving">Add the <c>save-notes</c> hint when the database has no database- or table-scope notes.</param>
    public static async Task TryAddDatabaseHintsAsync(
        CliRuntime runtime,
        KustoConfig config,
        NotesDocument? document,
        string clusterUrl,
        string database,
        IReadOnlyCollection<string>? tables,
        IReadOnlyCollection<NoteScope> surfacedScopes,
        bool suggestSaving,
        CancellationToken cancellationToken)
    {
        try
        {
            document ??= await runtime.NotesStore.ReadAsync(config, cancellationToken);
            AddDatabaseHints(runtime.Hints, config, document, clusterUrl, database, tables, surfacedScopes, suggestSaving, GetSeenFilter(runtime));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            runtime.Logger.LogDebug(ex, "Could not compute notes hints.");
        }
    }

    /// <summary>
    /// Adds query hints: notes for the database and its parents plus table notes whose table name
    /// appears as an identifier in <paramref name="queryText"/>, or a suggestion to save notes when the
    /// query reads at least one table.
    /// </summary>
    public static async Task TryAddQueryHintsAsync(
        CliRuntime runtime,
        KustoConfig config,
        string clusterUrl,
        string database,
        string queryText,
        CancellationToken cancellationToken)
    {
        try
        {
            var document = await runtime.NotesStore.ReadAsync(config, cancellationToken);
            var tables = FindReferencedNotedTables(document, clusterUrl, database, queryText);
            AddDatabaseHints(
                runtime.Hints,
                config,
                document,
                clusterUrl,
                database,
                tables,
                [],
                suggestSaving: ReferencesExternalData(queryText),
                GetSeenFilter(runtime));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            runtime.Logger.LogDebug(ex, "Could not compute query notes hints.");
        }
    }

    /// <summary>
    /// Whether the query reads anything outside itself (a table, function, or other database entity). Queries
    /// such as <c>print now()</c> or <c>range x from 1 to 3 step 1</c> analyze cleanly without any schema, so they don't.
    /// </summary>
    internal static bool ReferencesExternalData(string queryText)
    {
        var code = KustoCode.ParseAndAnalyze(queryText, GlobalState.Default);
        return code.GetDiagnostics().Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
    }

    private static Func<NoteScope, bool>? GetSeenFilter(CliRuntime runtime)
        => runtime.HintEmitter?.GetRecentlySeenNotesFilter();

    public static void AddDatabaseHints(
        HintCollector hints,
        KustoConfig config,
        NotesDocument document,
        string clusterUrl,
        string database,
        IReadOnlyCollection<string>? tables,
        IReadOnlyCollection<NoteScope> surfacedScopes,
        bool suggestSaving,
        Func<NoteScope, bool>? isRecentlySeen = null)
    {
        var databaseScope = NoteScope.ForDatabase(clusterUrl, database);
        var notesAvailable = BuildNotesAvailableHint(config, document, databaseScope, tables, surfacedScopes, hints.IsAgent, isRecentlySeen);
        if (notesAvailable is not null)
        {
            hints.Add(notesAvailable);
        }

        if (suggestSaving && !HasDatabaseOrTableNotes(document, databaseScope))
        {
            hints.Add(BuildSaveNotesHint(config, databaseScope, hints.IsAgent));
        }
    }

    /// <summary>
    /// Returns the noted table names in the database that appear in <paramref name="queryText"/> as a
    /// whole identifier (case-insensitive, word-boundary match). The query is not parsed, so names in
    /// comments or string literals also match.
    /// </summary>
    public static IReadOnlyList<string> FindReferencedNotedTables(NotesDocument document, string clusterUrl, string database, string queryText)
    {
        if (string.IsNullOrEmpty(queryText))
        {
            return [];
        }

        var databaseScope = NoteScope.ForDatabase(clusterUrl, database);
        return GetNotedTableScopes(document, databaseScope)
            .Select(scope => scope.Table!)
            .Where(table => Regex.IsMatch(
                queryText,
                $"(?<![A-Za-z0-9_]){Regex.Escape(table)}(?![A-Za-z0-9_])",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            .ToList();
    }

    /// <summary>
    /// Adds the <c>context</c> hint for agents unless the command is <c>context</c> or <c>notes</c>.
    /// It is shown at most once per 12 hours, and not within 12 hours of a <c>kusto context</c> run.
    /// </summary>
    public static void AddContextHintIfApplicable(HintCollector hints)
    {
        if (!hints.IsAgent || hints.ContextRunRecorded || hints.ContextHintSuppressed)
        {
            return;
        }

        hints.Add(new CliHint(
            HintIds.Context,
            null,
            AgentPrefix + "run 'kusto context' to see configured clusters, databases, and saved notes.",
            HintIds.ContextThrottle)
        {
            ShouldShow = static (state, now) => state.LastContextRunUtc is not { } last || now - last >= HintIds.ContextThrottle || last > now
        });
    }

    internal static CliHint? BuildNotesAvailableHint(
        KustoConfig config,
        NotesDocument document,
        NoteScope databaseScope,
        IReadOnlyCollection<string>? tables,
        IReadOnlyCollection<NoteScope> surfacedScopes,
        bool isAgent,
        Func<NoteScope, bool>? isRecentlySeen = null)
    {
        var surfaced = surfacedScopes.ToHashSet();
        bool Skip(NoteScope scope) => surfaced.Contains(scope) || (isRecentlySeen?.Invoke(scope) ?? false);
        var parentCounts = NotesManager.GetScopeChain(databaseScope)
            .Where(scope => !Skip(scope))
            .Select(scope => (scope.Kind, Count: document.GetNotes(scope).Count))
            .Where(item => item.Count > 0)
            .ToList();

        var tableFilter = tables?.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var tableScopes = GetNotedTableScopes(document, databaseScope)
            .Where(scope => !Skip(scope) && (tableFilter is null || tableFilter.Contains(scope.Table!)))
            .ToList();
        var tableNoteCount = tableScopes.Sum(scope => document.GetNotes(scope).Count);

        var total = parentCounts.Sum(item => item.Count) + tableNoteCount;
        if (total == 0)
        {
            return null;
        }

        var parts = parentCounts
            .Select(item => $"{item.Count.ToString(CultureInfo.InvariantCulture)} {item.Kind.ToString().ToLowerInvariant()}")
            .ToList();
        if (tableNoteCount > 0)
        {
            parts.Add(FormatTablePart(tableNoteCount, tableScopes.Select(scope => scope.Table!).ToList()));
        }

        var label = FormatDatabaseLabel(config, databaseScope);
        var verb = total == 1 ? "applies" : "apply";
        var commands = BuildReadCommands(config, databaseScope, tableScopes, hasParentNotes: parentCounts.Count > 0);
        var lead = isAgent ? $"{AgentPrefix}read them before writing queries: " : "Read them: ";
        var text = $"{NotesManager.FormatCount(total, "saved note")} {verb} to {label} ({string.Join(", ", parts)}). {lead}{commands}";

        var scopeKey = BuildScopeKey(databaseScope, tableScopes.Select(scope => scope.Table!));
        return new CliHint(HintIds.NotesAvailable, scopeKey, text, HintIds.NotesAvailableThrottle);
    }

    internal static CliHint BuildSaveNotesHint(KustoConfig config, NoteScope databaseScope, bool isAgent)
    {
        var label = FormatDatabaseLabel(config, databaseScope);
        var command = $"kusto notes add --cluster {NotesManager.QuoteArgument(NoteReferences.GetClusterLabel(config, databaseScope.ClusterUrl!))} --database {NotesManager.QuoteArgument(databaseScope.Database!)} \"...\"";
        const string writingTip = " Write notes as instructions for the next session; use --table only for facts about one table. " + NoteGuidance.Hygiene;
        const string snippetTip = " Save reusable 'let' statements with --kql --name <name> for 'kusto query --use <name>'.";
        var text = isAgent
            ? $"No saved notes for {label}. {AgentPrefix}if the user gave you durable facts (which tables to use, key columns, filters, gotchas) or reusable KQL, ask the user whether to save them for future sessions: {command}.{writingTip}{snippetTip}"
            : $"No saved notes for {label}. Save useful facts for next time: {command}.{writingTip}{snippetTip}";
        return new CliHint(HintIds.SaveNotes, BuildScopeKey(databaseScope, []), text, HintIds.SaveNotesThrottle);
    }

    private static string BuildReadCommands(KustoConfig config, NoteScope databaseScope, IReadOnlyList<NoteScope> tableScopes, bool hasParentNotes)
    {
        if (tableScopes.Count == 0)
        {
            return NotesManager.BuildShowCommand(config, databaseScope);
        }

        // 'notes show --table' includes inherited global/cluster/database notes.
        if (tableScopes.Count <= MaxTableCommands)
        {
            return string.Join(" and ", tableScopes.Select(scope => NotesManager.BuildShowCommand(config, scope)));
        }

        var list = $"kusto notes list --cluster {NotesManager.QuoteArgument(NoteReferences.GetClusterLabel(config, databaseScope.ClusterUrl!))} --database {NotesManager.QuoteArgument(databaseScope.Database!)}";
        return hasParentNotes ? $"{NotesManager.BuildShowCommand(config, databaseScope)} and {list}" : list;
    }

    private static string FormatTablePart(int noteCount, IReadOnlyList<string> tables)
    {
        var count = noteCount.ToString(CultureInfo.InvariantCulture);
        if (tables.Count == 1)
        {
            return $"{count} table {tables[0]}";
        }

        var names = string.Join(", ", tables.Take(MaxListedTableNames));
        return tables.Count > MaxListedTableNames ? $"{count} table: {names}, …" : $"{count} table: {names}";
    }

    private static string FormatDatabaseLabel(KustoConfig config, NoteScope databaseScope)
        => $"{NoteReferences.GetClusterLabel(config, databaseScope.ClusterUrl!)}/{databaseScope.Database}";

    private static string BuildScopeKey(NoteScope databaseScope, IEnumerable<string> tables)
    {
        var key = $"{databaseScope.ClusterUrl!.ToLowerInvariant()}|{databaseScope.Database!.ToLowerInvariant()}";
        var tableKey = string.Join(",", tables.Select(table => table.ToLowerInvariant()).Order(StringComparer.Ordinal));
        return tableKey.Length == 0 ? key : $"{key}|{tableKey}";
    }

    private static bool HasDatabaseOrTableNotes(NotesDocument document, NoteScope databaseScope)
        => document.GetNotes(databaseScope).Count > 0 || GetNotedTableScopes(document, databaseScope).Any();

    private static IEnumerable<NoteScope> GetNotedTableScopes(NotesDocument document, NoteScope databaseScope)
    {
        return document.Scopes
            .Where(entry => entry.Notes.Count > 0 && !string.IsNullOrWhiteSpace(entry.Table))
            .Select(entry => entry.GetScope())
            .Where(scope =>
                string.Equals(scope.ClusterUrl, databaseScope.ClusterUrl, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(scope.Database, databaseScope.Database, StringComparison.OrdinalIgnoreCase))
            .Distinct()
            .OrderBy(scope => scope.Table, StringComparer.OrdinalIgnoreCase);
    }
}
