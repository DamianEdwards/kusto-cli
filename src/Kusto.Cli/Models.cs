using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Kusto.Cli;

public sealed class CliOutput
{
    public string? Message { get; init; }
    public TabularData? Table { get; init; }
    public Dictionary<string, string?>? Properties { get; init; }
    [JsonIgnore]
    internal string? RawText { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WebExplorerUrl { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public QueryStatistics? Statistics { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public QueryVisualization? Visualization { get; init; }
    [JsonIgnore]
    public string? ChartHint { get; init; }
    [JsonIgnore]
    public string? ChartMessage { get; init; }
    [JsonIgnore]
    public string? HumanChart { get; init; }
    [JsonIgnore]
    public string? HumanChartAnsi { get; init; }
    [JsonIgnore]
    public string? MarkdownChart { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ChartOutputPath { get; init; }
    [JsonIgnore]
    public bool IsQueryResultTable { get; init; }

    /// <summary>
    /// Text rendered after the table for human and markdown output (for example a truncation notice).
    /// JSON output should carry the same information structurally via <see cref="JsonPayload"/>.
    /// </summary>
    [JsonIgnore]
    public string? Footer { get; init; }

    /// <summary>
    /// When set, replaces the default <see cref="CliOutput"/> shape for <c>--format json</c>.
    /// </summary>
    [JsonIgnore]
    public CliJsonPayload? JsonPayload { get; init; }

    /// <summary>
    /// Note scopes whose notes this command printed in full or wrote. Recorded in hint state on success so the
    /// <c>notes-available</c> hint doesn't point at notes the caller has just read or saved.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<NoteScope>? NoteScopesSeen { get; init; }
}

/// <summary>
/// A command-specific JSON document serialized through source-generated metadata so it stays AOT-safe.
/// </summary>
public sealed class CliJsonPayload
{
    private readonly Func<string> _serialize;

    private CliJsonPayload(Func<string> serialize)
    {
        _serialize = serialize;
    }

    public static CliJsonPayload Create<T>(T value, JsonTypeInfo<T> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        return new CliJsonPayload(() => JsonSerializer.Serialize(value, typeInfo));
    }


    public string Serialize() => _serialize();
}

internal sealed record HumanChartRenderResult(string PlainText, string? AnsiText);

public sealed class TabularData(IReadOnlyList<string> columns, IReadOnlyList<IReadOnlyList<string?>> rows)
{
    public static TabularData Empty { get; } = new([], []);

    public IReadOnlyList<string> Columns { get; } = columns;
    public IReadOnlyList<IReadOnlyList<string?>> Rows { get; } = rows;

    public bool TryGetColumnIndex(string columnName, out int columnIndex)
    {
        for (var i = 0; i < Columns.Count; i++)
        {
            if (string.Equals(Columns[i], columnName, StringComparison.OrdinalIgnoreCase))
            {
                columnIndex = i;
                return true;
            }
        }

        columnIndex = -1;
        return false;
    }
}

public sealed class TableSchemaDetails
{
    public Dictionary<string, string?> Properties { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public TabularData Columns { get; init; } = TabularData.Empty;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NotesMessage { get; init; }
}

public sealed class QueryExecutionResult(
    TabularData table,
    string? webExplorerUrl,
    QueryStatistics? statistics,
    QueryVisualization? visualization)
{
    public TabularData Table { get; } = table;
    public string? WebExplorerUrl { get; } = webExplorerUrl;
    public QueryStatistics? Statistics { get; } = statistics;
    public QueryVisualization? Visualization { get; } = visualization;
}

public sealed class QueryVisualization
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Visualization { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Title { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? XTitle { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? YTitle { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? XColumn { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? YColumns { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Series { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Kind { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Legend { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? YMin { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? YMax { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string?>? AdditionalProperties { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Raw { get; init; }
}

public sealed class QueryStatistics
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? ExecutionTimeSec { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public QueryCpuStatistics? Cpu { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? MemoryPeakPerNodeMb { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public QueryCacheStatistics? Cache { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public QueryNetworkStatistics? Network { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public QueryCountStatistics? Extents { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public QueryCountStatistics? Rows { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public QueryResultStatistics? Result { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, QueryCrossClusterStatistics>? CrossClusterBreakdown { get; init; }
}

public sealed class QueryCpuStatistics
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Total { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? QueryExecution { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? QueryPlanning { get; init; }
}

public sealed class QueryCacheStatistics
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? HotHitMb { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? HotMissMb { get; init; }
}

public sealed class QueryNetworkStatistics
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? CrossClusterMb { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? InterClusterMb { get; init; }
}

public sealed class QueryCountStatistics
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Scanned { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Total { get; init; }
}

public sealed class QueryResultStatistics
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? RowCount { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? SizeKb { get; init; }
}

public sealed class QueryCrossClusterStatistics
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CpuTotal { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? MemoryPeakMb { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? CacheHitMb { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? CacheMissMb { get; init; }
}

public sealed class KustoConfig
{
    public List<KnownCluster> Clusters { get; set; } = [];
    public string? DefaultClusterUrl { get; set; }
    public Dictionary<string, string> DefaultDatabases { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public SchemaCacheConfig SchemaCache { get; set; } = new();
    public bool IncludePrereleaseUpdates { get; set; }
    /// <summary><c>on</c> (default) or <c>off</c>. The <c>KUSTO_HINTS</c> environment variable takes precedence.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Hints { get; set; }
    /// <summary>Saved ADX dashboards; null when none are saved so existing config files stay unchanged.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<KnownDashboard>? Dashboards { get; set; }
    /// <summary>Named sign-ins managed by <c>kusto auth</c>; null when none exist so existing config files stay unchanged.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<KnownLogin>? Logins { get; set; }
}

/// <summary>
/// A named sign-in managed by the CLI. Holds only non-secret account coordinates; tokens live in the
/// OS-protected token cache and the sign-in record lives in the config directory's <c>auth/logins</c> folder.
/// </summary>
public sealed class KnownLogin
{
    public string Name { get; set; } = string.Empty;
    /// <summary>Tenant GUID, or <c>organizations</c> until the first sign-in resolves the account's tenant.</summary>
    public string TenantId { get; set; } = LoginConstants.OrganizationsTenant;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Account { get; set; }
    public string Cloud { get; set; } = LoginClouds.Public;
    /// <summary>Public client ID saved with <c>auth login --client-id</c>; null uses <c>KUSTO_LOGIN_CLIENT_ID</c> or Azure CLI's client ID.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ClientId { get; set; }
}

public sealed class KnownCluster
{
    public string Name { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ClusterAuthentication? Authentication { get; set; }
}

public sealed class KnownDashboard
{
    public string Name { get; set; } = string.Empty;
    public string Id { get; set; } = string.Empty;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Title { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; set; }
}

/// <summary>
/// Optional per-cluster authentication descriptor. When absent (null) the cluster
/// uses the default <c>DefaultAzureCredential</c> flow. When present with
/// <see cref="Mode"/> == <c>wam</c> the cluster is bound to a specific Windows work
/// account through the native broker. Never contains tokens or other secrets.
/// </summary>
public sealed class ClusterAuthentication
{
    public string Mode { get; set; } = ClusterAuthenticationModes.Default;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TenantId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Account { get; set; }
    /// <summary>Name of the <see cref="KnownLogin"/> used when <see cref="Mode"/> is <c>login</c>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Login { get; set; }
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

public static class ClusterAuthenticationModes
{
    public const string Default = "default";
    public const string Wam = "wam";
    public const string Login = "login";

    public static string GetDisplayName(ClusterAuthentication? authentication) =>
        IsLogin(authentication) ? $"{Login}:{authentication!.Login}" : authentication?.Mode ?? Default;

    public static bool IsLogin(ClusterAuthentication? authentication) =>
        authentication is not null && string.Equals(authentication.Mode, Login, StringComparison.OrdinalIgnoreCase);

    public static bool IsDefault(ClusterAuthentication? authentication) =>
        authentication is null ||
        string.Equals(authentication.Mode, Default, StringComparison.OrdinalIgnoreCase);

    public static bool IsWam(ClusterAuthentication? authentication) =>
        authentication is not null && string.Equals(authentication.Mode, Wam, StringComparison.OrdinalIgnoreCase);
}

public sealed class SchemaCacheConfig
{
    public bool Enabled { get; set; } = true;
    public string? Path { get; set; }
    public int TtlSeconds { get; set; } = SchemaCacheSettingsResolver.DefaultTtlSeconds;
    public List<SchemaCacheOverride> Overrides { get; set; } = [];
}

public sealed class SchemaCacheOverride
{
    public string ClusterUrl { get; set; } = string.Empty;
    public string Database { get; set; } = string.Empty;
    public int TtlSeconds { get; set; } = SchemaCacheSettingsResolver.DefaultTtlSeconds;
}

public sealed class OfflineTableDataExport
{
    /// <summary>
    /// Version 1 carries notes in <see cref="DatabaseSchemaCacheEntry.TableNotes"/>; version 2 carries
    /// schema-only entries plus the full <see cref="Notes"/> document.
    /// </summary>
    public const int CurrentFormatVersion = 2;

    public int FormatVersion { get; set; } = 1;
    public List<DatabaseSchemaCacheEntry> Entries { get; set; } = [];

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public NotesDocument? Notes { get; set; }
}

public sealed class ResolvedCluster(string? name, string url, ClusterAuthentication? authentication = null)
{
    public string? Name { get; } = name;
    public string Url { get; } = url;

    /// <summary>
    /// The authentication descriptor resolved for this cluster. Never null: clusters
    /// without an explicit descriptor resolve to the default (<c>DefaultAzureCredential</c>)
    /// mode so token acquisition can route explicitly per request.
    /// </summary>
    public ClusterAuthentication Authentication { get; } = authentication ?? new ClusterAuthentication();
}

/// <summary>
/// Validated, non-secret Kusto authentication metadata read from a cluster's
/// unauthenticated <c>/v1/rest/auth/metadata</c> endpoint.
/// </summary>
internal sealed record KustoAuthMetadata(string ClientId, Uri AuthorityHost, string Resource, string LoginEndpoint);

internal sealed class KustoAuthMetadataEnvelope
{
    [JsonPropertyName("AzureAD")]
    public KustoAzureAdMetadata? AzureAd { get; set; }
}

internal sealed class KustoAzureAdMetadata
{
    [JsonPropertyName("LoginEndpoint")]
    public string? LoginEndpoint { get; set; }
    [JsonPropertyName("KustoClientAppId")]
    public string? KustoClientAppId { get; set; }
    [JsonPropertyName("KustoServiceResourceId")]
    public string? KustoServiceResourceId { get; set; }
}

internal sealed class KustoRequestPayload
{
    public string Db { get; set; } = string.Empty;
    public string Csl { get; set; } = string.Empty;
    public KustoRequestProperties? Properties { get; set; }
}

internal sealed class KustoRequestProperties
{
    [JsonPropertyName("Options")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? Options { get; set; }

    [JsonPropertyName("Parameters")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? Parameters { get; set; }
}

internal sealed class KustoResponsePayload
{
    public List<KustoResponseTable>? Tables { get; set; }
}

internal sealed class KustoResponseTable
{
    public string? TableName { get; set; }
    public string? TableKind { get; set; }
    public List<KustoResponseColumn>? Columns { get; set; }
    public List<List<JsonElement>>? Rows { get; set; }
}

internal sealed class KustoResponseColumn
{
    public string? ColumnName { get; set; }
    public string? DataType { get; set; }
}

internal sealed class ParsedKustoTable(string? tableName, string? tableKind, IReadOnlyList<string> columns, IReadOnlyList<IReadOnlyList<string?>> rows)
{
    public string? TableName { get; } = tableName;
    public string? TableKind { get; } = tableKind;
    public IReadOnlyList<string> Columns { get; } = columns;
    public IReadOnlyList<IReadOnlyList<string?>> Rows { get; } = rows;
}

public sealed class DatabaseSchemaCacheEntry
{
    public int CacheFormatVersion { get; set; } = 1;
    public string ClusterUrl { get; set; } = string.Empty;
    public string DatabaseName { get; set; } = string.Empty;
    public DateTimeOffset CachedAtUtc { get; set; }
    public string? SchemaVersion { get; set; }
    public string SchemaJson { get; set; } = string.Empty;

    /// <summary>
    /// Legacy: table notes stored in the schema cache by earlier versions. Only read for migration into
    /// <see cref="INotesStore"/> and for importing format-version-1 offline data exports; never written to
    /// the cache. Remove in a later release.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, List<string>>? TableNotes { get; set; }
}

internal enum QueryChartKind
{
    Column,
    Bar,
    Line,
    Pie
}

internal enum QueryChartLayout
{
    Simple,
    Grouped,
    Stacked,
    Stacked100
}

internal sealed class QueryChartSeries(string name, IReadOnlyList<double> values)
{
    public string Name { get; } = name;
    public IReadOnlyList<double> Values { get; } = values;
}

internal sealed class QueryChartDefinition
{
    public QueryChartKind Kind { get; init; }
    public QueryChartLayout Layout { get; init; } = QueryChartLayout.Simple;
    public bool Horizontal { get; init; }
    public string? Title { get; init; }
    public string? XTitle { get; init; }
    public string? YTitle { get; init; }
    public IReadOnlyList<string> Categories { get; init; } = [];
    public IReadOnlyList<QueryChartSeries> Series { get; init; } = [];

    /// <summary>
    /// When the X axis values are datetimes, this carries their parsed values so renderers
    /// can use a proper DateTime axis instead of formatted strings.
    /// </summary>
    public DateTime[]? DateTimeCategories { get; init; }
}

internal sealed class QueryChartCompatibility
{
    public QueryChartDefinition? HumanChart { get; init; }
    public string? HumanReason { get; init; }
    public QueryChartDefinition? MarkdownChart { get; init; }
    public string? MarkdownReason { get; init; }
}
