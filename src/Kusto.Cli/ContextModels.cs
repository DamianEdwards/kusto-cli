using System.Text.Json.Serialization;

namespace Kusto.Cli;

/// <summary>
/// Options for <c>kusto context</c>. Focus values are already resolved and never come from configured defaults.
/// </summary>
public sealed record ContextOptions(
    string? FocusClusterUrl = null,
    string? FocusDatabase = null,
    int MaxChars = ContextManager.DefaultMaxChars);

/// <summary>JSON shape for <c>kusto context --format json</c>.</summary>
public sealed class ContextResult
{
    public int MaxChars { get; set; }
    public bool Truncated { get; set; }
    public ContextOmittedCounts Omitted { get; set; } = new();

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ContextFocusInfo? Focus { get; set; }

    public ContextDefaultsInfo Defaults { get; set; } = new();
    public int TotalNotes { get; set; }

    /// <summary>True when global notes are summaries only because their full text would use too much of the budget.</summary>
    public bool GlobalNotesSummarized { get; set; }

    public List<NoteListItem> GlobalNotes { get; set; } = [];
    public List<ContextClusterInfo> Clusters { get; set; } = [];
    public List<ContextDatabaseInfo> Databases { get; set; } = [];

    /// <summary>Saved ADX dashboards (<c>kusto dashboard add</c>).</summary>
    public List<ContextDashboardInfo> Dashboards { get; set; } = [];

    public List<NoteListItem> FocusedNotes { get; set; } = [];

    /// <summary>Saved KQL snippets (names and summaries) for <c>kusto query --use</c>.</summary>
    public List<ContextSnippetInfo> Snippets { get; set; } = [];

    public List<NoteListItem> NotesIndex { get; set; } = [];
    public List<string> Guidance { get; set; } = [];
    public List<ContextNextStep> NextSteps { get; set; } = [];
}

public sealed class ContextOmittedCounts
{
    public int Notes { get; set; }
    public int Clusters { get; set; }
    public int Databases { get; set; }
    public int Dashboards { get; set; }

    /// <summary>Notes shown as a one-line summary instead of their full text.</summary>
    public int SummarizedNotes { get; set; }
}

public sealed class ContextFocusInfo
{
    public string? Cluster { get; init; }
    public string? ClusterUrl { get; init; }
    public string? Database { get; init; }
}

public sealed class ContextDefaultsInfo
{
    public string? Cluster { get; init; }
    public string? ClusterUrl { get; init; }
    public string? Database { get; init; }
}

public sealed class ContextDashboardInfo
{
    public string Name { get; init; } = string.Empty;
    public string Id { get; init; } = string.Empty;
    public string Url { get; init; } = string.Empty;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Title { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; init; }
}

public sealed class ContextClusterInfo
{
    /// <summary>Saved cluster name, or null when the cluster is only known from notes or the schema cache.</summary>
    public string? Name { get; init; }
    public string Label { get; init; } = string.Empty;
    public string Url { get; init; } = string.Empty;
    public bool IsDefault { get; init; }
    public string? DefaultDatabase { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Authentication { get; init; }

    /// <summary>Notes saved on the cluster and its databases and tables.</summary>
    public int Notes { get; init; }
}

public sealed class ContextDatabaseInfo
{
    public string Cluster { get; init; } = string.Empty;
    public string ClusterUrl { get; init; } = string.Empty;
    public string Database { get; init; } = string.Empty;
    public bool IsDefault { get; init; }
    public int? CachedTables { get; init; }
    public DateTimeOffset? CachedAtUtc { get; init; }

    /// <summary>Notes saved on the database and its tables.</summary>
    public int Notes { get; init; }

    public List<ContextTableNotesInfo> TablesWithNotes { get; init; } = [];

    /// <summary>Tables with notes beyond those listed in <see cref="TablesWithNotes"/>.</summary>
    public int MoreTablesWithNotes { get; init; }
}

public sealed class ContextTableNotesInfo
{
    public string Table { get; init; } = string.Empty;
    public int Notes { get; init; }
}

public sealed class ContextSnippetInfo
{
    public string Name { get; init; } = string.Empty;
    public string? Ref { get; init; }

    /// <summary>Scope kind: global, cluster, database, or table.</summary>
    public string Scope { get; init; } = "global";

    public string Summary { get; init; } = string.Empty;

    /// <summary>A ready-to-run <c>kusto query --use</c> command for the snippet's scope.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Command { get; init; }
}

public sealed class ContextNextStep
{
    public string Command { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
}
