using System.Text.Json.Serialization;

namespace Kusto.Cli;

public enum NoteScopeKind
{
    Global,
    Cluster,
    Database,
    Table
}

/// <summary>
/// Identifies where a note applies. Invariant: <see cref="Table"/> requires <see cref="Database"/>,
/// which requires <see cref="ClusterUrl"/>. All-null is the global scope. Cluster URLs are always
/// normalized; database and table names are trimmed and compared case-insensitively.
/// </summary>
public readonly struct NoteScope : IEquatable<NoteScope>
{
    private NoteScope(string? clusterUrl, string? database, string? table)
    {
        ClusterUrl = clusterUrl;
        Database = database;
        Table = table;
    }

    public string? ClusterUrl { get; }
    public string? Database { get; }
    public string? Table { get; }

    public NoteScopeKind Kind =>
        Table is not null ? NoteScopeKind.Table :
        Database is not null ? NoteScopeKind.Database :
        ClusterUrl is not null ? NoteScopeKind.Cluster :
        NoteScopeKind.Global;

    public static NoteScope Global => default;

    public static NoteScope ForCluster(string clusterUrl) => Create(clusterUrl, null, null);

    public static NoteScope ForDatabase(string clusterUrl, string database) => Create(clusterUrl, database, null);

    public static NoteScope ForTable(string clusterUrl, string database, string table) => Create(clusterUrl, database, table);

    /// <summary>
    /// Creates a normalized scope, throwing <see cref="UserFacingException"/> when the scope invariants are violated.
    /// </summary>
    public static NoteScope Create(string? clusterUrl, string? database, string? table)
    {
        var normalizedCluster = string.IsNullOrWhiteSpace(clusterUrl) ? null : ClusterUtilities.NormalizeClusterUrl(clusterUrl.Trim());
        var normalizedDatabase = string.IsNullOrWhiteSpace(database) ? null : database.Trim();
        var normalizedTable = string.IsNullOrWhiteSpace(table) ? null : table.Trim();

        if (normalizedTable is not null && normalizedDatabase is null)
        {
            throw new UserFacingException("A table note scope requires a database.");
        }

        if (normalizedDatabase is not null && normalizedCluster is null)
        {
            throw new UserFacingException("A database note scope requires a cluster.");
        }

        return new NoteScope(normalizedCluster, normalizedDatabase, normalizedTable);
    }

    public bool Equals(NoteScope other)
    {
        return string.Equals(ClusterUrl, other.ClusterUrl, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(Database, other.Database, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(Table, other.Table, StringComparison.OrdinalIgnoreCase);
    }

    public override bool Equals(object? obj) => obj is NoteScope other && Equals(other);

    public override int GetHashCode()
    {
        var comparer = StringComparer.OrdinalIgnoreCase;
        return HashCode.Combine(
            ClusterUrl is null ? 0 : comparer.GetHashCode(ClusterUrl),
            Database is null ? 0 : comparer.GetHashCode(Database),
            Table is null ? 0 : comparer.GetHashCode(Table));
    }

    public static bool operator ==(NoteScope left, NoteScope right) => left.Equals(right);

    public static bool operator !=(NoteScope left, NoteScope right) => !left.Equals(right);

    public override string ToString()
    {
        return Kind switch
        {
            NoteScopeKind.Global => "global",
            NoteScopeKind.Cluster => $"cluster '{ClusterUrl}'",
            NoteScopeKind.Database => $"database '{Database}' on '{ClusterUrl}'",
            _ => $"table '{Table}' in database '{Database}' on '{ClusterUrl}'"
        };
    }
}

/// <summary>
/// The persisted notes file (<c>notes.json</c> in the app home directory).
/// </summary>
public sealed class NotesDocument
{
    public const int CurrentFormatVersion = 1;

    public int FormatVersion { get; set; } = CurrentFormatVersion;
    public List<string> Migrations { get; set; } = [];
    public List<NoteScopeEntry> Scopes { get; set; } = [];

    public NoteScopeEntry? FindScope(NoteScope scope)
        => Scopes.FirstOrDefault(entry => entry.GetScope() == scope);

    public IReadOnlyList<NoteEntry> GetNotes(NoteScope scope)
        => FindScope(scope)?.Notes ?? [];

    public NoteScopeEntry GetOrAddScope(NoteScope scope)
    {
        var existing = FindScope(scope);
        if (existing is not null)
        {
            return existing;
        }

        var entry = new NoteScopeEntry
        {
            ClusterUrl = scope.ClusterUrl,
            Database = scope.Database,
            Table = scope.Table
        };
        Scopes.Add(entry);
        return entry;
    }

    public bool RemoveScope(NoteScope scope)
        => Scopes.RemoveAll(entry => entry.GetScope() == scope) > 0;

    /// <summary>
    /// Appends a note unless the scope already contains a note with the same trimmed text.
    /// </summary>
    /// <returns><see langword="true"/> when the note was added.</returns>
    public bool AddNoteIfMissing(NoteScope scope, NoteEntry note)
    {
        var text = note.Text?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        var entry = GetOrAddScope(scope);
        if (entry.Notes.Any(existing => string.Equals(existing.Text?.Trim(), text, StringComparison.Ordinal)))
        {
            return false;
        }

        // Snippet names must stay unique within a scope, so an imported snippet never shadows an existing one.
        if (note.IsKqlSnippet && entry.FindSnippet(note.Name) is not null)
        {
            return false;
        }

        note.Text = text;
        entry.Notes.Add(note);
        return true;
    }

    public int CountNotes() => Scopes.Sum(entry => entry.Notes.Count);
}

public sealed class NoteScopeEntry
{
    public string? ClusterUrl { get; set; }
    public string? Database { get; set; }
    public string? Table { get; set; }
    public List<NoteEntry> Notes { get; set; } = [];

    public NoteScope GetScope() => NoteScope.Create(ClusterUrl, Database, Table);

    /// <summary>Finds a KQL snippet in this scope by name (case-insensitive).</summary>
    public NoteEntry? FindSnippet(string? name)
        => string.IsNullOrWhiteSpace(name)
            ? null
            : Notes.FirstOrDefault(note => note.IsKqlSnippet && string.Equals(note.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));
}

public static class NoteKinds
{
    public const string Text = "text";
    public const string Kql = "kql";
}

public sealed class NoteEntry
{
    /// <summary>Snippet name used by <c>kusto query --use</c>; set for KQL snippets only.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; set; }

    /// <summary><see cref="NoteKinds.Kql"/> for saved KQL snippets; <see langword="null"/> (written by older versions) means text.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Kind { get; set; }

    /// <summary>
    /// Optional one-line description of what a KQL snippet produces (<c>--description</c>). When absent, a
    /// leading <c>//</c> comment block in the snippet text describes it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; set; }

    public string Text { get; set; } = string.Empty;
    public DateTimeOffset? CreatedAtUtc { get; set; }
    public DateTimeOffset? UpdatedAtUtc { get; set; }

    [JsonIgnore]
    public bool IsKqlSnippet => string.Equals(Kind, NoteKinds.Kql, StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public string EffectiveKind => IsKqlSnippet ? NoteKinds.Kql : NoteKinds.Text;
}

/// <summary>JSON shape for <c>kusto notes list --format json</c>.</summary>
public sealed class NotesListResult
{
    public int Total { get; init; }
    public int Returned { get; init; }
    public bool Truncated { get; init; }
    public List<NoteListItem> Notes { get; init; } = [];
}

/// <summary>JSON shape for <c>kusto notes show --format json</c>.</summary>
public sealed class NotesShowResult
{
    public NoteScopeInfo Scope { get; init; } = new();
    public bool IncludesInherited { get; init; }
    public List<NoteListItem> Notes { get; init; } = [];
}

public sealed class NoteListItem
{
    public string? Ref { get; init; }
    public NoteScopeInfo Scope { get; init; } = new();
    public int Id { get; init; }

    /// <summary><c>text</c> or <c>kql</c>.</summary>
    public string Kind { get; init; } = NoteKinds.Text;

    /// <summary>Snippet name for <c>kql</c> notes.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; init; }

    /// <summary>For <c>kql</c> notes: the snippet description, from <c>--description</c> or its leading <c>//</c> comments.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; init; }

    /// <summary>For <c>kql</c> notes: a ready-to-run <c>kusto query --use</c> command for the snippet's scope.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UseCommand { get; init; }

    public string Summary { get; init; } = string.Empty;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Text { get; init; }

    public int Chars { get; init; }
    public DateTimeOffset? CreatedAtUtc { get; init; }
    public DateTimeOffset? UpdatedAtUtc { get; init; }
}

public sealed class NoteScopeInfo
{
    public string Kind { get; init; } = "global";
    public string? ClusterUrl { get; init; }
    public string? Cluster { get; init; }
    public string? Database { get; init; }
    public string? Table { get; init; }
}
