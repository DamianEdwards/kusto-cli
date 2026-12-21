using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;

namespace Kusto.Cli;

/// <summary>
/// Builds the bounded, offline <c>kusto context</c> overview from config, the schema cache, and saved notes.
/// Sections are filled greedily in priority order until the rendered output reaches the character budget.
/// </summary>
public sealed class ContextManager(
    INotesStore notesStore,
    OfflineTableDataStore offlineTableDataStore,
    IOutputFormatter outputFormatter,
    ILogger<ContextManager> logger) : IContextManager
{
    public const int DefaultMaxChars = 4_000;
    public const int MinMaxChars = 1_000;

    private const int MaxTablesWithNotesPerDatabase = 10;

    // Context JSON is written compactly (no indentation, nulls omitted, no HTML escaping) so the character
    // budget carries as much information as possible. The resolver stays source-generated for AOT.
    private static readonly JsonTypeInfo<ContextResult> CompactJsonTypeInfo = (JsonTypeInfo<ContextResult>)new JsonSerializerOptions(KustoJsonSerializerContext.Default.Options)
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    }.GetTypeInfo(typeof(ContextResult));

    private readonly INotesStore _notesStore = notesStore;
    private readonly OfflineTableDataStore _offlineTableDataStore = offlineTableDataStore;
    private readonly IOutputFormatter _outputFormatter = outputFormatter;
    private readonly ILogger<ContextManager> _logger = logger;

    public async Task<CliOutput> BuildAsync(KustoConfig config, ContextOptions options, OutputFormat format, CancellationToken cancellationToken)
    {
        if (options.MaxChars < MinMaxChars)
        {
            throw new UserFacingException(
                $"The --max-chars value must be at least {MinMaxChars.ToString("N0", CultureInfo.InvariantCulture)}.");
        }

        var document = await _notesStore.ReadAsync(config, cancellationToken);
        var cacheEntries = await ReadCacheEntriesAsync(config, cancellationToken);
        var notes = NotesManager.EnumerateOrdered(config, document).ToList();
        var focusCluster = options.FocusClusterUrl is null ? null : ClusterUtilities.NormalizeClusterUrl(options.FocusClusterUrl);
        var focusDatabase = string.IsNullOrWhiteSpace(options.FocusDatabase) ? null : options.FocusDatabase.Trim();
        var focus = new Focus(focusCluster, focusDatabase);

        var result = new ContextResult
        {
            MaxChars = options.MaxChars,
            Focus = focus.IsSet
                ? new ContextFocusInfo
                {
                    Cluster = focusCluster is null ? null : NoteReferences.GetClusterLabel(config, focusCluster),
                    ClusterUrl = focusCluster,
                    Database = focusDatabase
                }
                : null,
            Defaults = BuildDefaults(config),
            TotalNotes = notes.Count
        };

        var clusters = BuildClusters(config, notes, cacheEntries, focus);
        var databases = BuildDatabases(config, notes, cacheEntries, focus);
        var snippets = notes.Where(note => note.Note.IsKqlSnippet).ToList();
        result.Guidance = BuildGuidance(config, notes, clusters, databases, focus);
        result.NextSteps = BuildNextSteps(config, focus, databases, snippets);

        var candidates = new List<Candidate>();

        var globalNotes = notes.Where(note => note.Scope.Kind == NoteScopeKind.Global && !note.Note.IsKqlSnippet).ToList();
        result.GlobalNotesSummarized = globalNotes.Sum(note => note.Note.Text.Length) > options.MaxChars / 2;
        foreach (var note in globalNotes)
        {
            candidates.Add(CreateNoteCandidate(config, result.GlobalNotes, note, allowFullText: !result.GlobalNotesSummarized, fullTextExpected: true));
        }

        foreach (var cluster in clusters)
        {
            candidates.Add(new Candidate(CandidateKind.Cluster, [CreateListVariant(result.Clusters, cluster, cluster.Label.Length + cluster.Url.Length, summarized: false)]));
        }

        foreach (var database in databases)
        {
            candidates.Add(new Candidate(CandidateKind.Database, [CreateListVariant(result.Databases, database, database.Cluster.Length + database.Database.Length, summarized: false)]));
        }

        foreach (var dashboard in config.Dashboards ?? [])
        {
            var info = new ContextDashboardInfo
            {
                Name = dashboard.Name,
                Id = dashboard.Id,
                Url = DashboardDefinition.GetUrl(Guid.ParseExact(dashboard.Id, "D")).AbsoluteUri,
                Title = dashboard.Title,
                Description = dashboard.Description
            };
            candidates.Add(new Candidate(
                CandidateKind.Dashboard,
                [CreateListVariant(result.Dashboards, info, info.Name.Length + info.Url.Length + (info.Title?.Length ?? 0) + (info.Description?.Length ?? 0), summarized: false)]));
        }

        var remaining = new List<NotesManager.ScopedNote>();
        foreach (var note in notes.Where(note => note.Scope.Kind != NoteScopeKind.Global && !note.Note.IsKqlSnippet))
        {
            if (focus.Contains(note.Scope))
            {
                candidates.Add(CreateNoteCandidate(config, result.FocusedNotes, note, focus.AllowsFullText(note.Scope), fullTextExpected: focus.AllowsFullText(note.Scope)));
            }
            else
            {
                remaining.Add(note);
            }
        }

        foreach (var snippet in snippets.OrderBy(note => focus.Rank(note.Scope)))
        {
            var item = NotesManager.ToListItem(config, snippet, includeText: false);
            var info = new ContextSnippetInfo
            {
                Name = snippet.Note.Name ?? string.Empty,
                Ref = item.Ref,
                Scope = snippet.Scope.Kind.ToString().ToLowerInvariant(),
                Summary = item.Summary,
                Command = item.UseCommand
            };
            candidates.Add(new Candidate(
                CandidateKind.Note,
                [CreateListVariant(result.Snippets, info, info.Name.Length + (info.Ref?.Length ?? 0) + info.Summary.Length + (info.Command?.Length ?? 0), summarized: false)]));
        }

        foreach (var note in remaining.OrderBy(note => focus.Rank(note.Scope)))
        {
            candidates.Add(CreateNoteCandidate(config, result.NotesIndex, note, allowFullText: false, fullTextExpected: false));
        }

        var output = Fill(config, result, candidates, format);
        return new CliOutput
        {
            Message = output.Message,
            Footer = output.Footer,
            JsonPayload = output.JsonPayload,
            NoteScopesSeen = GetScopesShown(document, result)
        };
    }

    /// <summary>
    /// Scopes whose notes all appear in the global or focused sections, for hint state: <c>notes-available</c>
    /// shouldn't point at notes context just printed.
    /// </summary>
    private static List<NoteScope> GetScopesShown(NotesDocument document, ContextResult result)
    {
        var shown = new List<NoteScope>();
        var globalTextNotes = document.GetNotes(NoteScope.Global).Count(note => !note.IsKqlSnippet);
        if (globalTextNotes > 0 && result.GlobalNotes.Count(item => item.Text is not null) == globalTextNotes)
        {
            shown.Add(NoteScope.Global);
        }

        foreach (var group in result.FocusedNotes.Where(item => item.Text is not null).GroupBy(item => NoteScope.Create(item.Scope.ClusterUrl, item.Scope.Database, item.Scope.Table)))
        {
            if (group.Count() == document.GetNotes(group.Key).Count(note => !note.IsKqlSnippet))
            {
                shown.Add(group.Key);
            }
        }

        return shown;
    }

    private CliOutput Fill(KustoConfig config, ContextResult result, List<Candidate> candidates, OutputFormat format)
    {
        var maxChars = result.MaxChars;

        // First try everything; most configurations fit without truncation.
        var summarized = 0;
        foreach (var candidate in candidates)
        {
            var variant = candidate.Variants[0];
            variant.Add();
            if (variant.Summarized)
            {
                summarized++;
            }
        }

        result.Omitted = new ContextOmittedCounts { SummarizedNotes = summarized };
        result.Truncated = summarized > 0;
        var output = CreateOutput(config, result, format, BuildFooter(result.Omitted, maxChars));
        if (Measure(output, format) <= maxChars)
        {
            return output;
        }

        foreach (var candidate in candidates)
        {
            candidate.Variants[0].Remove();
        }

        // Reserve room for the worst-case footer and omitted counts so the final output can only shrink.
        var noteCandidates = candidates.Count(candidate => candidate.Kind == CandidateKind.Note);
        var reserved = new ContextOmittedCounts
        {
            Notes = noteCandidates,
            Clusters = candidates.Count(candidate => candidate.Kind == CandidateKind.Cluster),
            Databases = candidates.Count(candidate => candidate.Kind == CandidateKind.Database),
            Dashboards = candidates.Count(candidate => candidate.Kind == CandidateKind.Dashboard),
            SummarizedNotes = noteCandidates
        };
        var reservedFooter = BuildFooter(reserved, maxChars, includeZeroCounts: true);
        result.Omitted = reserved;
        result.Truncated = true;

        var actual = new ContextOmittedCounts();
        var currentLength = Measure(CreateOutput(config, result, format, reservedFooter), format);
        foreach (var candidate in candidates)
        {
            var added = false;
            foreach (var variant in candidate.Variants)
            {
                // Estimates are lower bounds, so skip rendering when an item clearly can't fit.
                if (currentLength + variant.Estimate > maxChars)
                {
                    continue;
                }

                variant.Add();
                var length = Measure(CreateOutput(config, result, format, reservedFooter), format);
                if (length <= maxChars)
                {
                    currentLength = length;
                    added = true;
                    if (variant.Summarized)
                    {
                        actual.SummarizedNotes++;
                    }

                    break;
                }

                variant.Remove();
            }

            if (!added)
            {
                switch (candidate.Kind)
                {
                    case CandidateKind.Note:
                        actual.Notes++;
                        break;
                    case CandidateKind.Cluster:
                        actual.Clusters++;
                        break;
                    case CandidateKind.Dashboard:
                        actual.Dashboards++;
                        break;
                    default:
                        actual.Databases++;
                        break;
                }
            }
        }

        result.Omitted = actual;
        result.Truncated = actual.Notes + actual.Clusters + actual.Databases + actual.Dashboards + actual.SummarizedNotes > 0;
        return CreateOutput(config, result, format, BuildFooter(actual, maxChars));
    }

    private CliOutput CreateOutput(KustoConfig config, ContextResult result, OutputFormat format, string? footer)
    {
        if (format == OutputFormat.Json)
        {
            return new CliOutput
            {
                JsonPayload = CliJsonPayload.Create(result, CompactJsonTypeInfo)
            };
        }

        return new CliOutput
        {
            Message = RenderText(config, result, markdown: format == OutputFormat.Markdown),
            Footer = footer
        };
    }

    private int Measure(CliOutput output, OutputFormat format)
    {
        if (format != OutputFormat.Human)
        {
            return _outputFormatter.Format(output, format).Length;
        }

        // Human output renders the message and footer through Hex1b, which only normalizes line endings and
        // trailing whitespace. Rendering through Hex1b for every candidate would be slow, so mirror it here.
        var text = string.IsNullOrWhiteSpace(output.Footer)
            ? output.Message ?? string.Empty
            : (output.Message ?? string.Empty).TrimEnd() + Environment.NewLine + Environment.NewLine + output.Footer;
        return NormalizeHumanText(text).Length;
    }

    internal static string NormalizeHumanText(string text)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var start = 0;
        while (start < lines.Length && string.IsNullOrWhiteSpace(lines[start]))
        {
            start++;
        }

        var end = lines.Length - 1;
        while (end >= start && string.IsNullOrWhiteSpace(lines[end]))
        {
            end--;
        }

        return string.Join(Environment.NewLine, lines[start..(end + 1)].Select(line => line.TrimEnd()));
    }

    private static string? BuildFooter(ContextOmittedCounts omitted, int maxChars, bool includeZeroCounts = false)
    {
        var omittedParts = new List<string>();
        if (includeZeroCounts || omitted.Notes > 0)
        {
            omittedParts.Add(NotesManager.FormatCount(omitted.Notes, "note"));
        }

        if (includeZeroCounts || omitted.Databases > 0)
        {
            omittedParts.Add(NotesManager.FormatCount(omitted.Databases, "database"));
        }

        if (includeZeroCounts || omitted.Clusters > 0)
        {
            omittedParts.Add(NotesManager.FormatCount(omitted.Clusters, "cluster"));
        }

        if (includeZeroCounts || omitted.Dashboards > 0)
        {
            omittedParts.Add(NotesManager.FormatCount(omitted.Dashboards, "dashboard"));
        }

        var details = new List<string>();
        if (omittedParts.Count > 0)
        {
            details.Add(string.Join(", ", omittedParts) + " omitted");
        }

        if (includeZeroCounts || omitted.SummarizedNotes > 0)
        {
            details.Add(NotesManager.FormatCount(omitted.SummarizedNotes, "note") + " shortened to summaries");
        }

        if (details.Count == 0)
        {
            return null;
        }

        return $"Output truncated to {maxChars.ToString(CultureInfo.InvariantCulture)} chars ({string.Join("; ", details)}). " +
               "Use --cluster/--database to focus, 'kusto notes list' for every note, or 'kusto notes show <ref>' for full text.";
    }

    private static string RenderText(KustoConfig config, ContextResult result, bool markdown)
    {
        var buffer = new StringBuilder();
        var bullet = markdown ? "- " : "  ";
        string Code(string value) => markdown ? $"`{value}`" : value;

        void Heading(string title)
        {
            buffer.AppendLine();
            buffer.AppendLine(markdown ? $"## {title}" : title);
            if (markdown)
            {
                buffer.AppendLine();
            }
        }

        void AppendNote(NoteListItem item)
        {
            var label = Code(item.Ref ?? $"{NoteReferences.DescribeScope(config, NoteScope.Create(item.Scope.ClusterUrl, item.Scope.Database, item.Scope.Table))} #{item.Id.ToString(CultureInfo.InvariantCulture)}");
            if (item.Text is null || string.Equals(item.Text, item.Summary, StringComparison.Ordinal))
            {
                buffer.AppendLine($"{bullet}{label}: {SanitizeLine(item.Text ?? item.Summary, markdown)}");
                return;
            }

            buffer.AppendLine($"{bullet}{label}:");
            var indent = markdown ? "  " : "    ";
            foreach (var line in item.Text.ReplaceLineEndings("\n").Split('\n'))
            {
                buffer.AppendLine(indent + SanitizeLine(line, markdown));
            }
        }

        buffer.AppendLine(markdown ? "# Kusto context" : "Kusto context");
        if (markdown)
        {
            buffer.AppendLine();
        }

        buffer.AppendLine("Local config, schema cache, and saved notes only (no network calls).");
        if (result.Focus is not null)
        {
            if (markdown)
            {
                buffer.AppendLine();
            }

            buffer.AppendLine($"Focus: {Code(DescribeFocus(result.Focus))}");
        }

        Heading("Defaults");
        if (result.Defaults.ClusterUrl is null)
        {
            buffer.AppendLine(config.Clusters.Count == 0
                ? $"{bullet}No default cluster. Add one: {Code("kusto cluster add <name> <url> --use")}"
                : $"{bullet}No default cluster. Set one: {Code("kusto cluster set-default <cluster>")}");
        }
        else
        {
            buffer.AppendLine($"{bullet}Cluster: {Code(result.Defaults.Cluster!)} ({result.Defaults.ClusterUrl})");
            buffer.AppendLine(result.Defaults.Database is null
                ? $"{bullet}Database: none. Set one: {Code($"kusto database set-default <database> --cluster {NotesManager.QuoteArgument(result.Defaults.Cluster!)}")}"
                : $"{bullet}Database: {Code(result.Defaults.Database)}");
        }

        if (result.GlobalNotes.Count > 0)
        {
            Heading("Global notes");
            foreach (var note in result.GlobalNotes)
            {
                AppendNote(note);
            }

            if (result.GlobalNotesSummarized)
            {
                buffer.AppendLine($"{bullet}Full text: {Code("kusto notes show --global")}");
            }
        }

        if (result.Clusters.Count > 0)
        {
            Heading("Clusters");
            foreach (var cluster in result.Clusters)
            {
                var details = new List<string>();
                if (cluster.Name is null)
                {
                    details.Add("not saved");
                }

                if (cluster.IsDefault)
                {
                    details.Add("default");
                }

                if (cluster.DefaultDatabase is not null)
                {
                    details.Add($"default database: {cluster.DefaultDatabase}");
                }

                if (cluster.Authentication is not null)
                {
                    details.Add($"auth: {cluster.Authentication}");
                }

                details.Add(NotesManager.FormatCount(cluster.Notes, "note"));
                buffer.AppendLine($"{bullet}{Code(cluster.Label)}: {cluster.Url} ({string.Join("; ", details)})");
            }
        }

        if (result.Databases.Count > 0)
        {
            Heading("Databases");
            foreach (var database in result.Databases)
            {
                var details = new List<string>();
                if (database.IsDefault)
                {
                    details.Add("default");
                }

                details.Add(database.CachedTables is int cachedTables
                    ? $"{NotesManager.FormatCount(cachedTables, "cached table")}{(database.CachedAtUtc is { } cachedAt ? $" ({cachedAt.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)})" : string.Empty)}"
                    : "schema not cached");
                details.Add(NotesManager.FormatCount(database.Notes, "note"));
                if (database.TablesWithNotes.Count > 0)
                {
                    var tables = database.TablesWithNotes
                        .Select(table => $"{table.Table} ({table.Notes.ToString(CultureInfo.InvariantCulture)})")
                        .ToList();
                    if (database.MoreTablesWithNotes > 0)
                    {
                        tables.Add($"+{database.MoreTablesWithNotes.ToString(CultureInfo.InvariantCulture)} more");
                    }

                    details.Add($"tables with notes: {string.Join(", ", tables)}");
                }

                buffer.AppendLine($"{bullet}{Code($"{database.Cluster}/{database.Database}")} ({string.Join("; ", details)})");
            }
        }

        if (result.Dashboards.Count > 0)
        {
            Heading("Dashboards (kusto dashboard show|export|open <name>)");
            foreach (var dashboard in result.Dashboards)
            {
                var title = dashboard.Title is null || string.Equals(dashboard.Title, dashboard.Name, StringComparison.Ordinal)
                    ? string.Empty
                    : $" \"{SanitizeLine(dashboard.Title, markdown)}\"";
                var description = dashboard.Description is null ? string.Empty : $": {SanitizeLine(dashboard.Description, markdown)}";
                buffer.AppendLine($"{bullet}{Code(dashboard.Name)}{title} ({dashboard.Url}){description}");
            }
        }

        if (result.FocusedNotes.Count > 0)
        {
            Heading($"Notes for {DescribeFocus(result.Focus!)}");
            foreach (var note in result.FocusedNotes)
            {
                AppendNote(note);
            }
        }

        if (result.Snippets.Count > 0)
        {
            Heading("KQL snippets (kusto query --use <name>)");
            foreach (var snippet in result.Snippets)
            {
                var location = snippet.Ref ?? snippet.Scope;
                buffer.AppendLine($"{bullet}{Code(snippet.Name)} ({location}): {SanitizeLine(snippet.Summary, markdown)}");
                if (snippet.Command is not null)
                {
                    buffer.AppendLine($"{(markdown ? "  " : "    ")}Run: {Code(snippet.Command)}");
                }
            }
        }

        if (result.NotesIndex.Count > 0)
        {
            Heading(result.Focus is null ? "Notes" : "Other notes");
            foreach (var note in result.NotesIndex)
            {
                AppendNote(note);
            }
        }

        if (result.Guidance.Count > 0)
        {
            Heading("Getting started");
            foreach (var line in result.Guidance)
            {
                buffer.AppendLine(bullet + line);
            }
        }

        Heading("Next steps");
        foreach (var step in result.NextSteps)
        {
            buffer.AppendLine($"{bullet}{Code(step.Command)}: {step.Description}");
        }

        return buffer.ToString().TrimEnd();
    }

    private static string SanitizeLine(string line, bool markdown)
        => markdown ? line : line.Replace("\t", "    ", StringComparison.Ordinal);

    private static string DescribeFocus(ContextFocusInfo focus)
    {
        if (focus.Cluster is null)
        {
            return $"database {focus.Database} (any cluster)";
        }

        return focus.Database is null ? focus.Cluster : $"{focus.Cluster}/{focus.Database}";
    }

    private async Task<IReadOnlyList<DatabaseSchemaCacheEntry>> ReadCacheEntriesAsync(KustoConfig config, CancellationToken cancellationToken)
    {
        try
        {
            return await _offlineTableDataStore.ReadAllEntriesAsync(config, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or UserFacingException)
        {
            _logger.LogWarning(ex, "Ignoring the schema cache while building context.");
            return [];
        }
    }

    private static ContextDefaultsInfo BuildDefaults(KustoConfig config)
    {
        if (string.IsNullOrWhiteSpace(config.DefaultClusterUrl))
        {
            return new ContextDefaultsInfo();
        }

        var clusterUrl = ClusterUtilities.NormalizeClusterUrl(config.DefaultClusterUrl);
        return new ContextDefaultsInfo
        {
            Cluster = NoteReferences.GetClusterLabel(config, clusterUrl),
            ClusterUrl = clusterUrl,
            Database = GetDefaultDatabase(config, clusterUrl)
        };
    }

    private static string? GetDefaultDatabase(KustoConfig config, string clusterUrl)
    {
        foreach (var pair in config.DefaultDatabases)
        {
            if (!string.IsNullOrWhiteSpace(pair.Value) &&
                string.Equals(ClusterUtilities.NormalizeClusterUrl(pair.Key), clusterUrl, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Value;
            }
        }

        return null;
    }

    private static List<ContextClusterInfo> BuildClusters(
        KustoConfig config,
        IReadOnlyList<NotesManager.ScopedNote> notes,
        IReadOnlyList<DatabaseSchemaCacheEntry> cacheEntries,
        Focus focus)
    {
        var urls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var cluster in config.Clusters.Where(cluster => !string.IsNullOrWhiteSpace(cluster.Url)))
        {
            urls.Add(ClusterUtilities.NormalizeClusterUrl(cluster.Url));
        }

        foreach (var note in notes.Where(note => note.Scope.ClusterUrl is not null))
        {
            urls.Add(note.Scope.ClusterUrl!);
        }

        foreach (var entry in cacheEntries)
        {
            urls.Add(entry.ClusterUrl);
        }

        var defaultClusterUrl = string.IsNullOrWhiteSpace(config.DefaultClusterUrl) ? null : ClusterUtilities.NormalizeClusterUrl(config.DefaultClusterUrl);
        return urls
            .Select(url =>
            {
                var saved = config.Clusters.FirstOrDefault(cluster =>
                    string.Equals(ClusterUtilities.NormalizeClusterUrl(cluster.Url), url, StringComparison.OrdinalIgnoreCase));
                return new ContextClusterInfo
                {
                    Name = saved?.Name,
                    Label = NoteReferences.GetClusterLabel(config, url),
                    Url = url,
                    IsDefault = string.Equals(url, defaultClusterUrl, StringComparison.OrdinalIgnoreCase),
                    DefaultDatabase = GetDefaultDatabase(config, url),
                    Authentication = saved is null || ClusterAuthenticationModes.IsDefault(saved.Authentication) ? null : ClusterAuthenticationModes.GetDisplayName(saved.Authentication),
                    Notes = notes.Count(note => string.Equals(note.Scope.ClusterUrl, url, StringComparison.OrdinalIgnoreCase))
                };
            })
            .OrderBy(cluster => focus.ClusterUrl is not null && string.Equals(cluster.Url, focus.ClusterUrl, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(cluster => cluster.Label, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static List<ContextDatabaseInfo> BuildDatabases(
        KustoConfig config,
        IReadOnlyList<NotesManager.ScopedNote> notes,
        IReadOnlyList<DatabaseSchemaCacheEntry> cacheEntries,
        Focus focus)
    {
        var keys = new Dictionary<(string ClusterUrl, string Database), string>(DatabaseKeyComparer.Instance);
        void AddKey(string clusterUrl, string database) => keys.TryAdd((clusterUrl, database), database);

        foreach (var pair in config.DefaultDatabases.Where(pair => !string.IsNullOrWhiteSpace(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value)))
        {
            AddKey(ClusterUtilities.NormalizeClusterUrl(pair.Key), pair.Value.Trim());
        }

        foreach (var entry in cacheEntries)
        {
            AddKey(entry.ClusterUrl, entry.DatabaseName);
        }

        foreach (var note in notes.Where(note => note.Scope.Database is not null))
        {
            AddKey(note.Scope.ClusterUrl!, note.Scope.Database!);
        }

        return keys
            .Select(pair =>
            {
                var (clusterUrl, database) = pair.Key;
                var cacheEntry = cacheEntries.FirstOrDefault(entry =>
                    string.Equals(entry.ClusterUrl, clusterUrl, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(entry.DatabaseName, database, StringComparison.OrdinalIgnoreCase));
                var databaseNotes = notes
                    .Where(note => string.Equals(note.Scope.ClusterUrl, clusterUrl, StringComparison.OrdinalIgnoreCase) &&
                                   string.Equals(note.Scope.Database, database, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                var tablesWithNotes = databaseNotes
                    .Where(note => note.Scope.Kind == NoteScopeKind.Table)
                    .GroupBy(note => note.Scope.Table!, StringComparer.OrdinalIgnoreCase)
                    .Select(group => new ContextTableNotesInfo { Table = group.First().Scope.Table!, Notes = group.Count() })
                    .ToList();
                return new ContextDatabaseInfo
                {
                    Cluster = NoteReferences.GetClusterLabel(config, clusterUrl),
                    ClusterUrl = clusterUrl,
                    Database = pair.Value,
                    IsDefault = string.Equals(GetDefaultDatabase(config, clusterUrl), database, StringComparison.OrdinalIgnoreCase),
                    CachedTables = cacheEntry is null ? null : TryCountTables(cacheEntry),
                    CachedAtUtc = cacheEntry?.CachedAtUtc,
                    Notes = databaseNotes.Count,
                    TablesWithNotes = [.. tablesWithNotes.Take(MaxTablesWithNotesPerDatabase)],
                    MoreTablesWithNotes = Math.Max(0, tablesWithNotes.Count - MaxTablesWithNotesPerDatabase)
                };
            })
            .OrderBy(database => focus.Rank(NoteScope.ForDatabase(database.ClusterUrl, database.Database)))
            .ThenBy(database => database.Cluster, StringComparer.OrdinalIgnoreCase)
            .ThenBy(database => database.Database, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static int? TryCountTables(DatabaseSchemaCacheEntry entry)
    {
        try
        {
            return DatabaseSchemaJson.GetTableNames(entry.SchemaJson, entry.DatabaseName).Count;
        }
        catch (UserFacingException)
        {
            return null;
        }
    }

    private static List<string> BuildGuidance(
        KustoConfig config,
        IReadOnlyList<NotesManager.ScopedNote> notes,
        IReadOnlyList<ContextClusterInfo> clusters,
        IReadOnlyList<ContextDatabaseInfo> databases,
        Focus focus)
    {
        var guidance = new List<string>();
        if (config.Clusters.Count == 0)
        {
            guidance.Add("No clusters are saved yet. Add one and make it the default: kusto cluster add <name> <url> --use (for example: kusto cluster add help https://help.kusto.windows.net/ --use).");
        }

        if (notes.Count == 0)
        {
            guidance.Add("No notes are saved yet. Notes keep durable facts (which tables to use, key columns, filters, gotchas) for future sessions: kusto notes add --global|--cluster <c>|--database <d>|--table <t> \"<text>\". Write them as instructions for the next session (for example 'Prefer X over Y because ...') and save facts about the whole database at --database scope, not on one table. " + NoteGuidance.Hygiene + " AI agents: ask the user before saving notes.");
        }

        if (focus.IsSet &&
            !clusters.Any(cluster => focus.ClusterUrl is not null && string.Equals(cluster.Url, focus.ClusterUrl, StringComparison.OrdinalIgnoreCase)) &&
            !databases.Any(database => focus.Contains(NoteScope.ForDatabase(database.ClusterUrl, database.Database))))
        {
            guidance.Add("Nothing is saved locally for the focused cluster or database. Explore it with 'kusto database list' or 'kusto table list' (these contact the cluster).");
        }

        return guidance;
    }

    /// <summary>
    /// Builds next steps for the most relevant database: the focus; otherwise the database with notes or snippets
    /// (the default database first, then the one with the most notes); otherwise the configured defaults. The snippet
    /// example only pairs a snippet with a cluster and database where it resolves.
    /// </summary>
    private static List<ContextNextStep> BuildNextSteps(
        KustoConfig config,
        Focus focus,
        IReadOnlyList<ContextDatabaseInfo> databases,
        IReadOnlyList<NotesManager.ScopedNote> snippets)
    {
        var (clusterUrl, databaseName) = SelectNextStepTarget(config, focus, databases);
        var cluster = clusterUrl is null ? "<cluster>" : NotesManager.QuoteArgument(NoteReferences.GetClusterLabel(config, clusterUrl));
        var database = databaseName is null ? "<database>" : NotesManager.QuoteArgument(databaseName);

        var steps = new List<ContextNextStep>();
        if (config.Clusters.Count == 0)
        {
            steps.Add(new ContextNextStep { Command = "kusto cluster add <name> <url> --use", Description = "Save a cluster and make it the default." });
        }

        steps.Add(new ContextNextStep
        {
            Command = $"kusto notes show --cluster {cluster} --database {database}",
            Description = "Full notes for the database, including inherited ones (add --table <table> for a table's notes)."
        });
        steps.Add(new ContextNextStep
        {
            Command = $"kusto table show <table> --cluster {cluster} --database {database}",
            Description = "Table schema and notes."
        });

        var snippetCommand = BuildSnippetExample(config, clusterUrl, databaseName, snippets);
        if (snippetCommand is not null)
        {
            steps.Add(new ContextNextStep
            {
                Command = snippetCommand,
                Description = "Run KQL with a saved snippet prepended."
            });
        }

        steps.Add(new ContextNextStep
        {
            Command = $"kusto notes add --cluster {cluster} --database {database} \"<instruction for the next session>\"",
            Description = "Save a durable fact (AI agents: ask the user first)."
        });
        return steps;
    }

    private static (string? ClusterUrl, string? Database) SelectNextStepTarget(
        KustoConfig config,
        Focus focus,
        IReadOnlyList<ContextDatabaseInfo> databases)
    {
        var defaultClusterUrl = string.IsNullOrWhiteSpace(config.DefaultClusterUrl) ? null : ClusterUtilities.NormalizeClusterUrl(config.DefaultClusterUrl);
        var noted = databases
            .Where(database => database.Notes > 0)
            .OrderByDescending(database => database.IsDefault && string.Equals(database.ClusterUrl, defaultClusterUrl, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(database => database.Notes)
            .ToList();

        if (focus.IsSet)
        {
            var focused = noted.FirstOrDefault(database => focus.Contains(NoteScope.ForDatabase(database.ClusterUrl, database.Database)));
            if (focus.ClusterUrl is not null)
            {
                return (focus.ClusterUrl, focus.Database ?? GetDefaultDatabase(config, focus.ClusterUrl) ?? focused?.Database);
            }

            return focused is not null
                ? (focused.ClusterUrl, focused.Database)
                : (defaultClusterUrl, focus.Database);
        }

        if (noted.Count > 0)
        {
            return (noted[0].ClusterUrl, noted[0].Database);
        }

        return (defaultClusterUrl, defaultClusterUrl is null ? null : GetDefaultDatabase(config, defaultClusterUrl));
    }

    private static string? BuildSnippetExample(
        KustoConfig config,
        string? clusterUrl,
        string? database,
        IReadOnlyList<NotesManager.ScopedNote> snippets)
    {
        int Rank(NoteScope scope)
        {
            if (scope.Kind == NoteScopeKind.Global)
            {
                return 2;
            }

            if (clusterUrl is null || !string.Equals(scope.ClusterUrl, clusterUrl, StringComparison.OrdinalIgnoreCase))
            {
                return 3;
            }

            if (scope.Kind == NoteScopeKind.Cluster)
            {
                return 1;
            }

            return database is not null && string.Equals(scope.Database, database, StringComparison.OrdinalIgnoreCase) ? 0 : 3;
        }

        var snippet = snippets
            .Where(item => !string.IsNullOrWhiteSpace(item.Note.Name))
            .OrderBy(item => Rank(item.Scope))
            .FirstOrDefault();
        if (snippet is null)
        {
            return null;
        }

        // A snippet resolves in its own scope and below, so pair it with the target only when the target is inside it.
        var name = snippet.Note.Name!;
        return Rank(snippet.Scope) <= 2 && clusterUrl is not null && database is not null
            ? KqlSnippets.BuildUseCommand(config, NoteScope.ForDatabase(clusterUrl, database), name)
            : KqlSnippets.BuildUseCommand(config, snippet.Scope, name);
    }

    /// <param name="fullTextExpected">Whether the section normally shows full text, so a summary counts as shortened.</param>
    private static Candidate CreateNoteCandidate(KustoConfig config, List<NoteListItem> target, NotesManager.ScopedNote note, bool allowFullText, bool fullTextExpected)
    {
        var summary = NotesManager.ToListItem(config, note, includeText: false);
        var labelLength = summary.Ref?.Length ?? 0;
        var summaryLosesText = fullTextExpected && !string.Equals(summary.Summary, note.Note.Text, StringComparison.Ordinal);
        var summaryVariant = CreateListVariant(target, summary, labelLength + summary.Summary.Length, summarized: summaryLosesText);
        if (!allowFullText)
        {
            return new Candidate(CandidateKind.Note, [summaryVariant]);
        }

        var full = NotesManager.ToListItem(config, note, includeText: true);
        return new Candidate(
            CandidateKind.Note,
            [CreateListVariant(target, full, labelLength + note.Note.Text.Length, summarized: false), summaryVariant]);
    }

    private static Variant CreateListVariant<T>(List<T> target, T item, int estimate, bool summarized)
        => new(() => target.Add(item), () => target.RemoveAt(target.Count - 1), estimate, summarized);

    private enum CandidateKind
    {
        Note,
        Cluster,
        Database,
        Dashboard
    }

    private sealed record Variant(Action Add, Action Remove, int Estimate, bool Summarized);

    private sealed record Candidate(CandidateKind Kind, IReadOnlyList<Variant> Variants);

    private sealed record Focus(string? ClusterUrl, string? Database)
    {
        public bool IsSet => ClusterUrl is not null || Database is not null;

        /// <summary>Whether a scope belongs to the focused cluster/database (global notes never do).</summary>
        public bool Contains(NoteScope scope)
        {
            if (!IsSet || scope.Kind == NoteScopeKind.Global)
            {
                return false;
            }

            if (ClusterUrl is not null && !string.Equals(scope.ClusterUrl, ClusterUrl, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (Database is null)
            {
                return true;
            }

            return scope.Kind == NoteScopeKind.Cluster
                ? ClusterUrl is not null
                : string.Equals(scope.Database, Database, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Full text is shown for the focused cluster's and database's own notes; table notes are summarized.</summary>
        public bool AllowsFullText(NoteScope scope)
            => scope.Kind == NoteScopeKind.Cluster || (scope.Kind == NoteScopeKind.Database && Database is not null);

        /// <summary>Lower ranks are more relevant to the focus.</summary>
        public int Rank(NoteScope scope)
        {
            if (Contains(scope))
            {
                return 0;
            }

            var sameCluster = ClusterUrl is not null && string.Equals(scope.ClusterUrl, ClusterUrl, StringComparison.OrdinalIgnoreCase);
            var sameDatabase = Database is not null && string.Equals(scope.Database, Database, StringComparison.OrdinalIgnoreCase);
            return sameCluster ? 1 : sameDatabase ? 2 : 3;
        }
    }

    private sealed class DatabaseKeyComparer : IEqualityComparer<(string ClusterUrl, string Database)>
    {
        public static readonly DatabaseKeyComparer Instance = new();

        public bool Equals((string ClusterUrl, string Database) x, (string ClusterUrl, string Database) y)
            => StringComparer.OrdinalIgnoreCase.Equals(x.ClusterUrl, y.ClusterUrl) &&
               StringComparer.OrdinalIgnoreCase.Equals(x.Database, y.Database);

        public int GetHashCode((string ClusterUrl, string Database) obj)
            => HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.ClusterUrl),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Database));
    }
}
