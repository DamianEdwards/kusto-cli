using System.Text;
using System.Text.RegularExpressions;
using Kusto.Language;

namespace Kusto.Cli;

/// <summary>
/// Saved KQL snippets: named notes of kind <c>kql</c> holding reusable <c>let</c> statements that
/// <c>kusto query --use</c> prepends to a query.
/// </summary>
internal static partial class KqlSnippets
{
    public const int MaxNameLength = 100;

    /// <summary>
    /// Validates a snippet name: a plain KQL identifier (letters, digits, underscores; not starting with a
    /// digit) that doesn't need brackets, so it can be used directly in queries.
    /// </summary>
    public static string ValidateName(string? name)
    {
        var trimmed = name?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            throw new UserFacingException("KQL snippets need a name: pass --name <name>.");
        }

        if (trimmed.Length > MaxNameLength ||
            !IdentifierPattern().IsMatch(trimmed) ||
            !string.Equals(KustoFacts.BracketNameIfNecessary(trimmed), trimmed, StringComparison.Ordinal))
        {
            throw new UserFacingException(
                $"'{trimmed}' isn't a valid snippet name. Use a KQL identifier such as 'aspireCliEvents': letters, digits, and underscores, not starting with a digit, and not a KQL keyword.");
        }

        return trimmed;
    }

    /// <summary>
    /// Checks that snippet text parses as statements a query can follow (for example <c>let</c>
    /// statements that each end with <c>;</c>). Only syntax is checked; names aren't resolved.
    /// </summary>
    public static void ValidateText(string text)
    {
        QueryValidator.Validate(
            text + "\nprint 0",
            "The KQL snippet is invalid",
            " Snippets should be 'let' statements, each ending with ';', that a query can follow.");
    }

    /// <summary>
    /// Splits <c>--use</c> values (repeatable, comma-separated) into distinct, validated names in order.
    /// </summary>
    public static IReadOnlyList<string> ParseNames(IEnumerable<string>? values)
    {
        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in values ?? [])
        {
            foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var name = ValidateName(part);
                if (seen.Add(name))
                {
                    names.Add(name);
                }
            }
        }

        return names;
    }

    /// <summary>
    /// Resolves each name from the query's cluster and database with inheritance. The nearest scope wins:
    /// table, then database, cluster, and global. A table snippet applies when only one table in the database
    /// defines the name, or when exactly one of the tables that define it appears in the query text.
    /// </summary>
    public static IReadOnlyList<ResolvedSnippet> Resolve(
        KustoConfig config,
        NotesDocument document,
        string clusterUrl,
        string database,
        IReadOnlyList<string> names,
        string queryText)
    {
        var databaseScope = NoteScope.ForDatabase(clusterUrl, database);
        var parentScopes = NotesManager.GetScopeChain(databaseScope).Reverse().ToList();
        var tableEntries = document.Scopes
            .Where(entry => !string.IsNullOrWhiteSpace(entry.Table))
            .Select(entry => (Entry: entry, Scope: entry.GetScope()))
            .Where(item =>
                string.Equals(item.Scope.ClusterUrl, databaseScope.ClusterUrl, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(item.Scope.Database, databaseScope.Database, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var resolved = new List<ResolvedSnippet>();
        var missing = new List<string>();
        foreach (var name in names)
        {
            var tableMatches = tableEntries
                .Select(item => (item.Scope, Note: item.Entry.FindSnippet(name)))
                .Where(item => item.Note is not null)
                .ToList();
            if (tableMatches.Count > 1)
            {
                var referenced = tableMatches.Where(item => ContainsIdentifier(queryText, item.Scope.Table!)).ToList();
                if (referenced.Count != 1)
                {
                    var tables = string.Join(", ", tableMatches.Select(item => item.Scope.Table).Order(StringComparer.OrdinalIgnoreCase));
                    throw new UserFacingException(
                        $"Snippet '{name}' is saved for several tables in {NoteReferences.GetClusterLabel(config, clusterUrl)}/{database} ({tables}). Mention exactly one of those tables in the query, or rename one of the snippets.");
                }

                tableMatches = referenced;
            }

            if (tableMatches.Count == 1)
            {
                resolved.Add(new ResolvedSnippet(name, tableMatches[0].Scope, tableMatches[0].Note!));
                continue;
            }

            var match = parentScopes
                .Select(scope => (Scope: scope, Note: document.FindScope(scope)?.FindSnippet(name)))
                .FirstOrDefault(item => item.Note is not null);
            if (match.Note is null)
            {
                missing.Add(name);
                continue;
            }

            resolved.Add(new ResolvedSnippet(name, match.Scope, match.Note));
        }

        if (missing.Count > 0)
        {
            var label = $"{NoteReferences.GetClusterLabel(config, clusterUrl)}/{database}";
            var list = string.Join(", ", missing.Select(name => $"'{name}'"));
            var noun = missing.Count == 1 ? "snippet" : "snippets";
            throw new UserFacingException(
                $"No KQL {noun} named {list} saved for {label} or its tables, cluster, or global scope. " +
                $"List snippets with 'kusto notes list --kql --cluster {NotesManager.QuoteArgument(NoteReferences.GetClusterLabel(config, clusterUrl))} --database {NotesManager.QuoteArgument(database)}', " +
                "or save one with 'kusto notes add --kql --name <name> ...'.");
        }

        return resolved;
    }

    /// <summary>Prepends snippet text, in the order requested, to the query.</summary>
    public static string Combine(IReadOnlyList<ResolvedSnippet> snippets, string queryText)
    {
        if (snippets.Count == 0)
        {
            return queryText;
        }

        var builder = new StringBuilder();
        foreach (var snippet in snippets)
        {
            builder.Append(snippet.Note.Text.Trim()).Append('\n');
        }

        return builder.Append(queryText).ToString();
    }

    private static bool ContainsIdentifier(string text, string identifier)
        => Regex.IsMatch(
            text,
            $"(?<![A-Za-z0-9_]){Regex.Escape(identifier)}(?![A-Za-z0-9_])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant)]
    private static partial Regex IdentifierPattern();

    internal sealed record ResolvedSnippet(string Name, NoteScope Scope, NoteEntry Note);
}
