using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Kusto.Cli;

/// <summary>
/// Filters for <c>kusto notes list</c>. Filters never apply configured defaults: an omitted option matches
/// every value. <see cref="ExactScope"/> limits results to the scope kind named by the narrowest filter.
/// </summary>
public sealed record NotesListOptions(
    string? ClusterUrl = null,
    string? Database = null,
    string? Table = null,
    bool Global = false,
    string? Search = null,
    int Take = NotesManager.DefaultListTake,
    bool ExactScope = false,
    bool Full = false,
    bool KqlOnly = false);

public sealed class NotesManager(
    INotesStore notesStore,
    IKustoService kustoService,
    IConfirmationPrompt confirmationPrompt,
    TextWriter standardError,
    ILogger<NotesManager> logger,
    TimeProvider? timeProvider = null) : INotesManager
{
    public const int DefaultListTake = 50;
    public const int SummaryMaxLength = 100;
    public const int LongNoteWarningThreshold = 2_000;
    public const int MaxNoteLength = 16_000;

    private const int MaxPurgeItemsInPrompt = 20;

    private readonly INotesStore _notesStore = notesStore;
    private readonly IKustoService _kustoService = kustoService;
    private readonly IConfirmationPrompt _confirmationPrompt = confirmationPrompt;
    private readonly TextWriter _standardError = standardError;
    private readonly ILogger<NotesManager> _logger = logger;
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public async Task<CliOutput> ListAsync(KustoConfig config, NotesListOptions options, CancellationToken cancellationToken)
    {
        if (options.Take <= 0)
        {
            throw new UserFacingException("The --take value must be a positive integer.");
        }

        if (options.Global && (options.ClusterUrl is not null || options.Database is not null || options.Table is not null))
        {
            throw new UserFacingException("--global can't be combined with --cluster, --database, or --table.");
        }

        var document = await _notesStore.ReadAsync(config, cancellationToken);
        var terms = (options.Search ?? string.Empty)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var matches = EnumerateOrdered(config, document)
            .Where(item => MatchesListFilter(item.Scope, options))
            .Where(item => !options.KqlOnly || item.Note.IsKqlSnippet)
            .Where(item => terms.Length == 0 || MatchesSearch(config, item, terms))
            .ToList();

        var returned = matches.Take(options.Take).ToList();
        var items = returned.Select(item => ToListItem(config, item, options.Full)).ToList();
        var truncated = matches.Count > returned.Count;
        var payload = new NotesListResult
        {
            Total = matches.Count,
            Returned = items.Count,
            Truncated = truncated,
            Notes = items
        };

        if (matches.Count == 0)
        {
            var message = document.CountNotes() == 0
                ? "No notes saved yet. Save one with: kusto notes add --global|--cluster <c>|--database <d>|--table <t> \"<text>\""
                : options.KqlOnly && terms.Length == 0 && !document.Scopes.Any(entry => entry.Notes.Any(note => note.IsKqlSnippet))
                    ? "No KQL snippets saved yet. Save reusable 'let' statements with: kusto notes add --kql --name <name> --database <d> --file <path>"
                    : "No notes match the given filters.";
            return new CliOutput
            {
                Message = message,
                JsonPayload = CliJsonPayload.Create(payload, KustoJsonSerializerContext.Default.NotesListResult)
            };
        }

        var rows = new List<IReadOnlyList<string?>>();
        foreach (var item in items)
        {
            var refText = item.Ref ?? $"#{item.Id.ToString(CultureInfo.InvariantCulture)}";
            var updated = item.UpdatedAtUtc?.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            rows.Add(options.Full
                ? [refText, DescribeScopeColumn(config, item), WithKindLabel(item, item.Text, multiline: true), updated]
                : [refText, DescribeScopeColumn(config, item), WithKindLabel(item, item.Summary, multiline: false), item.Chars.ToString(CultureInfo.InvariantCulture), updated]);
        }

        var table = options.Full
            ? new TabularData(["Ref", "Scope", "Note", "Updated"], rows)
            : new TabularData(["Ref", "Scope", "Summary", "Chars", "Updated"], rows);

        return new CliOutput
        {
            Table = table,
            Footer = truncated
                ? $"Showing {items.Count.ToString(CultureInfo.InvariantCulture)} of {matches.Count.ToString(CultureInfo.InvariantCulture)} notes. Narrow with --cluster/--database/--table/--search, or use 'kusto notes show <ref>' for full text."
                : null,
            JsonPayload = CliJsonPayload.Create(payload, KustoJsonSerializerContext.Default.NotesListResult)
        };
    }

    public async Task<CliOutput> ShowAsync(
        KustoConfig config,
        NoteScope scope,
        int? noteId,
        bool includeInherited,
        CancellationToken cancellationToken)
    {
        var document = await _notesStore.ReadAsync(config, cancellationToken);
        var scopeDescription = NoteReferences.DescribeScope(config, scope);

        List<ScopedNote> notes;
        if (noteId is int id)
        {
            EnsurePositiveId(id);
            var scopeNotes = document.GetNotes(scope);
            if (id > scopeNotes.Count)
            {
                throw new UserFacingException($"Note {id.ToString(CultureInfo.InvariantCulture)} was not found for {scopeDescription}. Run 'kusto notes list' to see note refs.");
            }

            notes = [new ScopedNote(scope, id, scopeNotes[id - 1])];
            includeInherited = false;
        }
        else
        {
            var chain = includeInherited ? GetScopeChain(scope) : [scope];
            notes = [.. chain.SelectMany(current => document.GetNotes(current).Select((note, index) => new ScopedNote(current, index + 1, note)))];
        }

        var payload = new NotesShowResult
        {
            Scope = ToScopeInfo(config, scope),
            IncludesInherited = includeInherited,
            Notes = [.. notes.Select(note => ToListItem(config, note, includeText: true))]
        };
        var jsonPayload = CliJsonPayload.Create(payload, KustoJsonSerializerContext.Default.NotesShowResult);

        if (notes.Count == 0)
        {
            return new CliOutput
            {
                Message = includeInherited && scope.Kind != NoteScopeKind.Global
                    ? $"No notes found for {scopeDescription} or its parent scopes."
                    : $"No notes found for {scopeDescription}.",
                JsonPayload = jsonPayload
            };
        }

        var rows = payload.Notes
            .Select(item => (IReadOnlyList<string?>)[item.Ref ?? $"#{item.Id.ToString(CultureInfo.InvariantCulture)}", DescribeScopeColumn(config, item), WithKindLabel(item, item.Text, multiline: true)])
            .ToList();

        return new CliOutput
        {
            Table = new TabularData(["Ref", "Scope", "Note"], rows),
            JsonPayload = jsonPayload
        };
    }

    public async Task<CliOutput> AddAsync(KustoConfig config, NoteScope scope, string text, CancellationToken cancellationToken)
    {
        var normalizedText = ValidateNoteText(text);
        var now = _timeProvider.GetUtcNow();
        var id = await _notesStore.UpdateAsync(config, document =>
        {
            var entry = document.GetOrAddScope(scope);
            entry.Notes.Add(new NoteEntry
            {
                Text = normalizedText,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            });
            return entry.Notes.Count;
        }, cancellationToken);

        var noteRef = NoteReferences.TryFormat(config, scope, id);
        return new CliOutput
        {
            Message = $"Saved note {noteRef ?? id.ToString(CultureInfo.InvariantCulture)} to {scope}.",
            JsonPayload = BuildMutationPayload(config, scope, id, new NoteEntry { Text = normalizedText, CreatedAtUtc = now, UpdatedAtUtc = now })
        };
    }

    public async Task<CliOutput> AddSnippetAsync(KustoConfig config, NoteScope scope, string name, string text, CancellationToken cancellationToken)
    {
        var snippetName = KqlSnippets.ValidateName(name);
        var normalizedText = ValidateNoteText(text);
        KqlSnippets.ValidateText(normalizedText);
        var now = _timeProvider.GetUtcNow();
        var note = new NoteEntry
        {
            Name = snippetName,
            Kind = NoteKinds.Kql,
            Text = normalizedText,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };
        var id = await _notesStore.UpdateAsync(config, document =>
        {
            var entry = document.GetOrAddScope(scope);
            if (entry.FindSnippet(snippetName) is { } existing)
            {
                var existingId = entry.Notes.IndexOf(existing) + 1;
                var existingRef = NoteReferences.TryFormat(config, scope, existingId) ?? existingId.ToString(CultureInfo.InvariantCulture);
                throw new UserFacingException(
                    $"A KQL snippet named '{existing.Name}' already exists for {NoteReferences.DescribeScope(config, scope)} ({existingRef}). Choose another name, or replace its text with 'kusto notes update {existingRef} -'.");
            }

            entry.Notes.Add(note);
            return entry.Notes.Count;
        }, cancellationToken);

        var noteRef = NoteReferences.TryFormat(config, scope, id);
        return new CliOutput
        {
            Message = $"Saved KQL snippet '{snippetName}' as {noteRef ?? id.ToString(CultureInfo.InvariantCulture)} to {scope}. Use it with: kusto query --use {snippetName} \"...\"",
            JsonPayload = BuildMutationPayload(config, scope, id, note)
        };
    }

    public async Task<CliOutput> UpdateAsync(KustoConfig config, NoteReference reference, string text, CancellationToken cancellationToken)
    {
        EnsurePositiveId(reference.Id);
        var normalizedText = ValidateNoteText(text);
        var now = _timeProvider.GetUtcNow();
        var updated = await _notesStore.UpdateAsync(config, document =>
        {
            var note = FindNote(config, document, reference);
            if (note.IsKqlSnippet)
            {
                KqlSnippets.ValidateText(normalizedText);
            }

            note.Text = normalizedText;
            note.UpdatedAtUtc = now;
            return new NoteEntry
            {
                Name = note.Name,
                Kind = note.Kind,
                Text = note.Text,
                CreatedAtUtc = note.CreatedAtUtc,
                UpdatedAtUtc = note.UpdatedAtUtc
            };
        }, cancellationToken);

        var noteRef = NoteReferences.TryFormat(config, reference.Scope, reference.Id);
        return new CliOutput
        {
            Message = $"Updated note {noteRef ?? reference.Id.ToString(CultureInfo.InvariantCulture)} in {reference.Scope}.",
            JsonPayload = BuildMutationPayload(config, reference.Scope, reference.Id, updated)
        };
    }

    public async Task<CliOutput> DeleteAsync(KustoConfig config, NoteReference reference, CancellationToken cancellationToken)
    {
        EnsurePositiveId(reference.Id);
        var remainingAfter = await _notesStore.UpdateAsync(config, document =>
        {
            _ = FindNote(config, document, reference);
            var entry = document.FindScope(reference.Scope)!;
            entry.Notes.RemoveAt(reference.Id - 1);
            var shifted = entry.Notes.Count - (reference.Id - 1);
            if (entry.Notes.Count == 0)
            {
                document.RemoveScope(reference.Scope);
            }

            return shifted;
        }, cancellationToken);

        var noteRef = NoteReferences.TryFormat(config, reference.Scope, reference.Id) ?? reference.Id.ToString(CultureInfo.InvariantCulture);
        var message = $"Deleted note {noteRef} from {reference.Scope}.";
        if (remainingAfter > 0)
        {
            message += $" Later notes in this scope moved up by one, so their refs changed; run 'kusto notes list' before using other refs.";
        }

        return new CliOutput { Message = message };
    }

    public async Task<CliOutput> ClearAsync(KustoConfig config, NoteScope? scope, bool force, CancellationToken cancellationToken)
    {
        var document = await _notesStore.ReadAsync(config, cancellationToken);
        var matching = document.Scopes.Where(entry => entry.Notes.Count > 0 && MatchesClear(entry.GetScope(), scope)).ToList();
        var total = matching.Sum(entry => entry.Notes.Count);
        var target = DescribeClearTarget(config, scope);
        if (total == 0)
        {
            return new CliOutput { Message = $"No notes found for {target}." };
        }

        if (!force)
        {
            var prompt = scope is null
                ? $"Clear all {FormatCount(total, "note")} in every scope?"
                : $"Clear {FormatCount(total, "note")} for {target}{DescribeDescendants(matching, scope.Value)}?";
            if (!await _confirmationPrompt.ConfirmAsync(prompt, cancellationToken))
            {
                return new CliOutput { Message = "Operation cancelled." };
            }
        }

        var removed = await _notesStore.UpdateAsync(config, current =>
        {
            var count = 0;
            current.Scopes.RemoveAll(entry =>
            {
                if (!MatchesClear(entry.GetScope(), scope))
                {
                    return false;
                }

                count += entry.Notes.Count;
                return true;
            });
            return count;
        }, cancellationToken);

        return new CliOutput { Message = $"Cleared {FormatCount(removed, "note")} for {target}." };
    }

    public async Task<CliOutput> PurgeAsync(
        KustoConfig config,
        string? clusterUrl,
        string? database,
        bool force,
        CancellationToken cancellationToken)
    {
        var document = await _notesStore.ReadAsync(config, cancellationToken);
        var candidates = document.Scopes
            .Where(entry => entry.Notes.Count > 0)
            .Select(entry => (Scope: entry.GetScope(), Count: entry.Notes.Count))
            .Where(item => item.Scope.Kind is NoteScopeKind.Database or NoteScopeKind.Table)
            .Where(item => clusterUrl is null || string.Equals(item.Scope.ClusterUrl, clusterUrl, StringComparison.OrdinalIgnoreCase))
            .Where(item => database is null || string.Equals(item.Scope.Database, database, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (candidates.Count == 0)
        {
            return new CliOutput { Message = "No database or table notes to check." };
        }

        var stale = new List<(NoteScope Scope, int Count)>();
        var skipped = new List<string>();
        foreach (var clusterGroup in candidates.GroupBy(item => item.Scope.ClusterUrl!, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var resolvedCluster = ClusterUtilities.ResolveClusterForUrl(config, clusterGroup.Key);
            var clusterLabel = NoteReferences.GetClusterLabel(config, clusterGroup.Key);

            HashSet<string> liveDatabases;
            try
            {
                liveDatabases = await GetNamesAsync(resolvedCluster, null, ".show databases | project DatabaseName", "DatabaseName", cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Skipping notes purge for {ClusterUrl}.", clusterGroup.Key);
                skipped.Add($"cluster '{clusterLabel}': {ErrorMapper.Map(ex)}");
                continue;
            }

            foreach (var databaseGroup in clusterGroup.GroupBy(item => item.Scope.Database!, StringComparer.OrdinalIgnoreCase))
            {
                if (!liveDatabases.Contains(databaseGroup.Key))
                {
                    stale.AddRange(databaseGroup);
                    continue;
                }

                var tableScopes = databaseGroup.Where(item => item.Scope.Kind == NoteScopeKind.Table).ToList();
                if (tableScopes.Count == 0)
                {
                    continue;
                }

                HashSet<string> liveTables;
                try
                {
                    liveTables = await GetNamesAsync(resolvedCluster, databaseGroup.Key, ".show tables | project TableName", "TableName", cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Skipping notes purge for {ClusterUrl}/{Database}.", clusterGroup.Key, databaseGroup.Key);
                    skipped.Add($"database '{clusterLabel}/{databaseGroup.Key}': {ErrorMapper.Map(ex)}");
                    continue;
                }

                stale.AddRange(tableScopes.Where(item => !liveTables.Contains(item.Scope.Table!)));
            }
        }

        var skippedText = skipped.Count == 0
            ? null
            : "Skipped (couldn't be checked, notes kept):" + string.Concat(skipped.Select(item => $"{Environment.NewLine}  - {item}"));

        if (stale.Count == 0)
        {
            return new CliOutput { Message = JoinLines("No notes for missing databases or tables were found.", skippedText) };
        }

        var staleNotes = stale.Sum(item => item.Count);
        var staleDatabases = stale.Count(item => item.Scope.Kind == NoteScopeKind.Database);
        var staleTables = stale.Count(item => item.Scope.Kind == NoteScopeKind.Table);
        var summary = $"{FormatCount(staleNotes, "note")} saved for {FormatCount(staleDatabases, "database")} and {FormatCount(staleTables, "table")} that no longer exist";

        if (!force)
        {
            var prompt = new StringBuilder();
            if (skippedText is not null)
            {
                prompt.AppendLine(skippedText);
            }

            prompt.AppendLine("Notes to remove:");
            foreach (var item in stale.Take(MaxPurgeItemsInPrompt))
            {
                prompt.AppendLine($"  - {NoteReferences.DescribeScope(config, item.Scope)} ({FormatCount(item.Count, "note")})");
            }

            if (stale.Count > MaxPurgeItemsInPrompt)
            {
                prompt.AppendLine($"  ...and {(stale.Count - MaxPurgeItemsInPrompt).ToString(CultureInfo.InvariantCulture)} more");
            }

            prompt.Append($"Remove {summary}?");
            if (!await _confirmationPrompt.ConfirmAsync(prompt.ToString(), cancellationToken))
            {
                return new CliOutput { Message = "Operation cancelled." };
            }
        }

        var staleScopes = stale.Select(item => item.Scope).ToHashSet();
        var removed = await _notesStore.UpdateAsync(config, current =>
        {
            var count = 0;
            current.Scopes.RemoveAll(entry =>
            {
                if (!staleScopes.Contains(entry.GetScope()))
                {
                    return false;
                }

                count += entry.Notes.Count;
                return true;
            });
            return count;
        }, cancellationToken);

        return new CliOutput
        {
            Message = JoinLines(
                $"Removed {FormatCount(removed, "note")} saved for {FormatCount(staleDatabases, "database")} and {FormatCount(staleTables, "table")} that no longer exist.",
                skippedText)
        };
    }

    public async Task<CliOutput> ExportAsync(KustoConfig config, string filePath, CancellationToken cancellationToken)
    {
        var exportPath = Path.GetFullPath(filePath);
        var directory = Path.GetDirectoryName(exportPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var document = await _notesStore.ReadAsync(config, cancellationToken);
        var export = new NotesDocument
        {
            Scopes = [.. document.Scopes.Where(entry => entry.Notes.Count > 0)]
        };

        await using (var stream = File.Create(exportPath))
        {
            await JsonSerializer.SerializeAsync(stream, export, KustoJsonSerializerContext.Default.NotesDocument, cancellationToken);
        }

        return new CliOutput
        {
            Message = $"Exported {FormatCount(export.CountNotes(), "note")} to '{exportPath}'."
        };
    }

    public async Task<CliOutput> ImportAsync(KustoConfig config, string filePath, CancellationToken cancellationToken)
    {
        var importPath = Path.GetFullPath(filePath);
        if (!File.Exists(importPath))
        {
            throw new UserFacingException($"Notes file '{importPath}' was not found.");
        }

        var json = await File.ReadAllTextAsync(importPath, cancellationToken);
        var imported = ParseImportFile(json, importPath);
        var added = imported.Count == 0
            ? 0
            : await _notesStore.UpdateAsync(
                config,
                document => imported.Count(item => document.AddNoteIfMissing(item.Scope, item.Note)),
                cancellationToken);

        var skipped = imported.Count - added;
        var message = $"Imported {FormatCount(added, "note")} from '{importPath}'.";
        if (skipped > 0)
        {
            message += $" Skipped {FormatCount(skipped, "note")} that already existed.";
        }

        return new CliOutput { Message = message };
    }

    /// <summary>
    /// Formats notes stored directly on <paramref name="scope"/> for inline display in show commands.
    /// </summary>
    public static string? BuildInlineNotes(NotesDocument document, NoteScope scope, string heading)
    {
        var notes = document.GetNotes(scope);
        if (notes.Count == 0)
        {
            return null;
        }

        var buffer = new StringBuilder();
        buffer.AppendLine(heading);
        for (var i = 0; i < notes.Count; i++)
        {
            buffer.Append((i + 1).ToString(CultureInfo.InvariantCulture));
            buffer.Append(". ");
            if (notes[i].IsKqlSnippet)
            {
                buffer.AppendLine(FormatKindLabel(notes[i].Name));
            }

            buffer.AppendLine(notes[i].Text);
        }

        return buffer.ToString().TrimEnd();
    }

    /// <summary>
    /// Builds a one-line pointer to notes inherited from the parent scopes of <paramref name="scope"/>,
    /// or <see langword="null"/> when there are none.
    /// </summary>
    public static string? BuildInheritedNotesPointer(KustoConfig config, NotesDocument document, NoteScope scope)
    {
        var parents = GetScopeChain(scope).Where(current => current != scope).Reverse().ToList();
        var counts = parents
            .Select(parent => (parent.Kind, Count: document.GetNotes(parent).Count))
            .Where(item => item.Count > 0)
            .ToList();
        var total = counts.Sum(item => item.Count);
        if (total == 0)
        {
            return null;
        }

        var kinds = string.Join("/", counts.Select(item => item.Kind.ToString().ToLowerInvariant()));
        var verb = total == 1 ? "applies" : "apply";
        return $"{FormatCount(total, "more note")} {verb} from {kinds} scope: {BuildShowCommand(config, scope)}";
    }

    public static string BuildShowCommand(KustoConfig config, NoteScope scope)
    {
        var builder = new StringBuilder("kusto notes show");
        if (scope.ClusterUrl is not null)
        {
            builder.Append(" --cluster ").Append(QuoteArgument(NoteReferences.GetClusterLabel(config, scope.ClusterUrl)));
        }

        if (scope.Database is not null)
        {
            builder.Append(" --database ").Append(QuoteArgument(scope.Database));
        }

        if (scope.Table is not null)
        {
            builder.Append(" --table ").Append(QuoteArgument(scope.Table));
        }

        if (scope.Kind == NoteScopeKind.Global)
        {
            builder.Append(" --global");
        }

        return builder.ToString();
    }

    internal static string BuildSummary(string text)
    {
        var firstLine = text
            .ReplaceLineEndings("\n")
            .Split('\n')
            .Select(line => line.Trim())
            .FirstOrDefault(line => line.Length > 0) ?? string.Empty;
        return firstLine.Length <= SummaryMaxLength
            ? firstLine
            : string.Concat(firstLine.AsSpan(0, SummaryMaxLength - 1).TrimEnd(), "…");
    }

    internal static IReadOnlyList<NoteScope> GetScopeChain(NoteScope scope)
    {
        var chain = new List<NoteScope> { NoteScope.Global };
        if (scope.Kind >= NoteScopeKind.Cluster)
        {
            chain.Add(NoteScope.ForCluster(scope.ClusterUrl!));
        }

        if (scope.Kind >= NoteScopeKind.Database)
        {
            chain.Add(NoteScope.ForDatabase(scope.ClusterUrl!, scope.Database!));
        }

        if (scope.Kind == NoteScopeKind.Table)
        {
            chain.Add(scope);
        }

        return chain;
    }

    private string ValidateNoteText(string text)
    {
        var trimmed = text?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            throw new UserFacingException("Note text can't be empty.");
        }

        if (trimmed.Length > MaxNoteLength)
        {
            throw new UserFacingException(
                $"Notes are limited to {MaxNoteLength.ToString("N0", CultureInfo.InvariantCulture)} characters; this one has {trimmed.Length.ToString("N0", CultureInfo.InvariantCulture)}. Split it into smaller, focused notes.");
        }

        if (trimmed.Length > LongNoteWarningThreshold)
        {
            _standardError.WriteLine(
                $"kusto: warning: This note is {trimmed.Length.ToString("N0", CultureInfo.InvariantCulture)} characters. Long notes cost context in every future session; consider splitting into focused notes.");
        }

        return trimmed;
    }

    private static NoteEntry FindNote(KustoConfig config, NotesDocument document, NoteReference reference)
    {
        var entry = document.FindScope(reference.Scope);
        if (entry is null || reference.Id > entry.Notes.Count)
        {
            throw new UserFacingException(
                $"Note {reference.Id.ToString(CultureInfo.InvariantCulture)} was not found for {NoteReferences.DescribeScope(config, reference.Scope)}. Run 'kusto notes list' to see current note refs.");
        }

        return entry.Notes[reference.Id - 1];
    }

    private async Task<HashSet<string>> GetNamesAsync(
        ResolvedCluster cluster,
        string? database,
        string command,
        string columnName,
        CancellationToken cancellationToken)
    {
        var result = await _kustoService.ExecuteManagementCommandAsync(cluster, database, command, null, cancellationToken);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var columnIndex = result.TryGetColumnIndex(columnName, out var index) ? index : 0;
        foreach (var row in result.Rows)
        {
            if (columnIndex < row.Count && !string.IsNullOrWhiteSpace(row[columnIndex]))
            {
                names.Add(row[columnIndex]!);
            }
        }

        return names;
    }

    private static List<(NoteScope Scope, NoteEntry Note)> ParseImportFile(string json, string importPath)
    {
        JsonDocument parsed;
        try
        {
            parsed = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new UserFacingException($"Notes file '{importPath}' isn't valid JSON.", ex);
        }

        using (parsed)
        {
            if (parsed.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new UserFacingException($"Notes file '{importPath}' isn't a notes export.");
            }

            var hasScopes = HasProperty(parsed.RootElement, "scopes");
            var hasEntries = HasProperty(parsed.RootElement, "entries");
            if (!hasScopes && !hasEntries)
            {
                throw new UserFacingException($"Notes file '{importPath}' isn't a notes export or offline-data export.");
            }

            var result = new List<(NoteScope Scope, NoteEntry Note)>();
            try
            {
                if (hasScopes)
                {
                    var document = parsed.RootElement.Deserialize(KustoJsonSerializerContext.Default.NotesDocument)
                        ?? throw new UserFacingException($"Notes file '{importPath}' is empty.");
                    if (document.FormatVersion > NotesDocument.CurrentFormatVersion)
                    {
                        throw new UserFacingException("This notes file was written by a newer kusto version. Run 'kusto update' and try again.");
                    }

                    AddScopes(result, document.Scopes);
                    return result;
                }

                var export = parsed.RootElement.Deserialize(KustoJsonSerializerContext.Default.OfflineTableDataExport)
                    ?? throw new UserFacingException($"Notes file '{importPath}' is empty.");
                if (export.FormatVersion is not (1 or 2))
                {
                    throw new UserFacingException($"Offline data format version '{export.FormatVersion.ToString(CultureInfo.InvariantCulture)}' is not supported.");
                }

                if (export.FormatVersion == 1)
                {
                    foreach (var entry in export.Entries ?? [])
                    {
                        if (string.IsNullOrWhiteSpace(entry.ClusterUrl) || string.IsNullOrWhiteSpace(entry.DatabaseName))
                        {
                            continue;
                        }

                        foreach (var (tableName, notes) in OfflineTableDataStore.NormalizeLegacyNotes(entry.TableNotes))
                        {
                            var scope = NoteScope.ForTable(entry.ClusterUrl, entry.DatabaseName, tableName);
                            result.AddRange(notes.Select(note => (scope, new NoteEntry { Text = note })));
                        }
                    }
                }
                else
                {
                    AddScopes(result, export.Notes?.Scopes);
                }

                return result;
            }
            catch (JsonException ex)
            {
                throw new UserFacingException($"Notes file '{importPath}' has an unexpected format.", ex);
            }
        }
    }

    private static void AddScopes(List<(NoteScope Scope, NoteEntry Note)> result, IEnumerable<NoteScopeEntry?>? scopes)
    {
        foreach (var scopeEntry in scopes ?? [])
        {
            if (scopeEntry is null)
            {
                continue;
            }

            NoteScope scope;
            try
            {
                scope = scopeEntry.GetScope();
            }
            catch (UserFacingException ex)
            {
                throw new UserFacingException($"The notes file contains an invalid note scope: {ex.Message}", ex);
            }

            result.AddRange((scopeEntry.Notes ?? [])
                .Where(note => note is not null && !string.IsNullOrWhiteSpace(note.Text))
                .Select(note => (scope, note)));
        }
    }

    private static bool HasProperty(JsonElement element, string name)
        => element.EnumerateObject().Any(property => string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase));

    internal static IEnumerable<ScopedNote> EnumerateOrdered(KustoConfig config, NotesDocument document)
    {
        return document.Scopes
            .Select(entry => (Entry: entry, Scope: entry.GetScope()))
            .OrderBy(item => item.Scope.Kind)
            .ThenBy(item => item.Scope.ClusterUrl is null ? string.Empty : NoteReferences.GetClusterLabel(config, item.Scope.ClusterUrl), StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Scope.Database ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Scope.Table ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .SelectMany(item => item.Entry.Notes.Select((note, index) => new ScopedNote(item.Scope, index + 1, note)));
    }

    private static bool MatchesListFilter(NoteScope scope, NotesListOptions options)
    {
        if (options.Global)
        {
            return scope.Kind == NoteScopeKind.Global;
        }

        if (options.ClusterUrl is not null && !string.Equals(scope.ClusterUrl, options.ClusterUrl, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (options.Database is not null && !string.Equals(scope.Database, options.Database, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (options.Table is not null && !string.Equals(scope.Table, options.Table, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!options.ExactScope)
        {
            return true;
        }

        var requestedKind =
            options.Table is not null ? NoteScopeKind.Table :
            options.Database is not null ? NoteScopeKind.Database :
            options.ClusterUrl is not null ? NoteScopeKind.Cluster :
            NoteScopeKind.Global;
        return scope.Kind == requestedKind;
    }

    private static bool MatchesSearch(KustoConfig config, ScopedNote item, string[] terms)
    {
        var haystack = string.Join(
            '\n',
            item.Note.Text,
            item.Note.Name ?? string.Empty,
            item.Scope.ClusterUrl ?? string.Empty,
            item.Scope.ClusterUrl is null ? string.Empty : NoteReferences.GetClusterLabel(config, item.Scope.ClusterUrl),
            item.Scope.Database ?? string.Empty,
            item.Scope.Table ?? string.Empty);
        return terms.All(term => haystack.Contains(term, StringComparison.OrdinalIgnoreCase));
    }

    private static bool MatchesClear(NoteScope candidate, NoteScope? target)
    {
        if (target is not NoteScope scope)
        {
            return true;
        }

        if (scope.Kind == NoteScopeKind.Global)
        {
            return candidate.Kind == NoteScopeKind.Global;
        }

        return string.Equals(candidate.ClusterUrl, scope.ClusterUrl, StringComparison.OrdinalIgnoreCase) &&
               (scope.Database is null || string.Equals(candidate.Database, scope.Database, StringComparison.OrdinalIgnoreCase)) &&
               (scope.Table is null || string.Equals(candidate.Table, scope.Table, StringComparison.OrdinalIgnoreCase));
    }

    private static string DescribeClearTarget(KustoConfig config, NoteScope? scope)
    {
        if (scope is not NoteScope value)
        {
            return "every scope";
        }

        if (value.Kind == NoteScopeKind.Global)
        {
            return "the global scope";
        }

        var cluster = NoteReferences.GetClusterLabel(config, value.ClusterUrl!);
        return value.Kind switch
        {
            NoteScopeKind.Cluster => $"cluster '{cluster}'",
            NoteScopeKind.Database => $"database '{value.Database}' on '{cluster}'",
            _ => $"table '{value.Table}' in database '{value.Database}' on '{cluster}'"
        };
    }

    private static string DescribeDescendants(IEnumerable<NoteScopeEntry> matching, NoteScope scope)
    {
        var descendants = matching
            .Select(entry => (Kind: entry.GetScope().Kind, entry.Notes.Count))
            .Where(item => item.Kind > scope.Kind)
            .GroupBy(item => item.Kind)
            .OrderBy(group => group.Key)
            .Select(group => $"{group.Sum(item => item.Count).ToString(CultureInfo.InvariantCulture)} {group.Key.ToString().ToLowerInvariant()}")
            .ToList();
        return descendants.Count == 0 ? string.Empty : $" (including {string.Join(" and ", descendants)} notes)";
    }

    internal static NoteListItem ToListItem(KustoConfig config, ScopedNote item, bool includeText)
    {
        return new NoteListItem
        {
            Ref = NoteReferences.TryFormat(config, item.Scope, item.Id),
            Scope = ToScopeInfo(config, item.Scope),
            Id = item.Id,
            Kind = item.Note.EffectiveKind,
            Name = item.Note.IsKqlSnippet ? item.Note.Name : null,
            Summary = BuildSummary(item.Note.Text),
            Text = includeText ? item.Note.Text : null,
            Chars = item.Note.Text.Length,
            CreatedAtUtc = item.Note.CreatedAtUtc,
            UpdatedAtUtc = item.Note.UpdatedAtUtc
        };
    }

    internal static NoteScopeInfo ToScopeInfo(KustoConfig config, NoteScope scope)
    {
        return new NoteScopeInfo
        {
            Kind = scope.Kind.ToString().ToLowerInvariant(),
            ClusterUrl = scope.ClusterUrl,
            Cluster = scope.ClusterUrl is null ? null : NoteReferences.GetClusterLabel(config, scope.ClusterUrl),
            Database = scope.Database,
            Table = scope.Table
        };
    }

    private static string DescribeScopeColumn(KustoConfig config, NoteListItem item)
        => item.Ref is null
            ? NoteReferences.DescribeScope(config, NoteScope.Create(item.Scope.ClusterUrl, item.Scope.Database, item.Scope.Table))
            : item.Scope.Kind;

    private static CliJsonPayload BuildMutationPayload(KustoConfig config, NoteScope scope, int id, NoteEntry note)
        => CliJsonPayload.Create(
            ToListItem(config, new ScopedNote(scope, id, note), includeText: true),
            KustoJsonSerializerContext.Default.NoteListItem);

    /// <summary>Label shown before KQL snippets in human and markdown output, such as <c>[kql aspireCliEvents]</c>.</summary>
    internal static string FormatKindLabel(string? name)
        => string.IsNullOrWhiteSpace(name) ? $"[{NoteKinds.Kql}]" : $"[{NoteKinds.Kql} {name}]";

    private static string? WithKindLabel(NoteListItem item, string? value, bool multiline)
    {
        if (!string.Equals(item.Kind, NoteKinds.Kql, StringComparison.Ordinal))
        {
            return value;
        }

        var label = FormatKindLabel(item.Name);
        return multiline ? label + Environment.NewLine + value : $"{label} {value}";
    }

    internal static string QuoteArgument(string value)
    {
        return value.Any(character => char.IsWhiteSpace(character) || character is '"' or '\'')
            ? $"\"{value.Replace("\"", "\\\"", StringComparison.Ordinal)}\""
            : value;
    }

    internal static string FormatCount(int count, string noun)
        => $"{count.ToString(CultureInfo.InvariantCulture)} {(count == 1 ? noun : noun + "s")}";

    private static string JoinLines(string first, string? second)
        => second is null ? first : first + Environment.NewLine + second;

    private static void EnsurePositiveId(int id)
    {
        if (id <= 0)
        {
            throw new UserFacingException("The note number must be a positive integer.");
        }
    }

    internal sealed record ScopedNote(NoteScope Scope, int Id, NoteEntry Note);
}
