using Microsoft.Extensions.Logging;

namespace Kusto.Cli;

public interface IConfigStore
{
    Task<KustoConfig> LoadAsync(CancellationToken cancellationToken);
    Task SaveAsync(KustoConfig config, CancellationToken cancellationToken);
}

public interface IKustoConnectionResolver
{
    ResolvedCluster ResolveCluster(KustoConfig config, string? clusterReference);
    string ResolveDatabase(KustoConfig config, string clusterUrl, string? databaseOverride);
}

public interface ITokenProvider
{
    Task<string> GetTokenAsync(ResolvedCluster cluster, CancellationToken cancellationToken);
}

/// <summary>
/// Explicit interactive/broker authentication operations for WAM-configured clusters.
/// Query-time token acquisition never goes through this seam; it stays silent via
/// <see cref="ITokenProvider"/>.
/// </summary>
public interface IClusterAuthenticationService
{
    Task LoginAsync(ResolvedCluster cluster, CancellationToken cancellationToken);
    Task<bool> LogoutAsync(ResolvedCluster cluster, CancellationToken cancellationToken);
}

public interface IKustoService
{
    Task<TabularData> ExecuteManagementCommandAsync(
        ResolvedCluster cluster,
        string? database,
        string command,
        IReadOnlyDictionary<string, string>? queryParameters,
        CancellationToken cancellationToken);
    Task<QueryExecutionResult> ExecuteQueryAsync(
        ResolvedCluster cluster,
        string database,
        string query,
        bool includeStatistics,
        CancellationToken cancellationToken);

    /// <summary>
    /// Runs a query with an optional <paramref name="timeout"/> that sets Kusto's <c>servertimeout</c> request
    /// property and how long the client waits.
    /// </summary>
    Task<QueryExecutionResult> ExecuteQueryAsync(
        ResolvedCluster cluster,
        string database,
        string query,
        bool includeStatistics,
        TimeSpan? timeout,
        CancellationToken cancellationToken)
        => ExecuteQueryAsync(cluster, database, query, includeStatistics, cancellationToken);
}

public interface IOutputFormatter
{
    string Format(CliOutput output, OutputFormat format);
}

public interface ITableSchemaProvider
{
    Task<TableSchemaDetails> GetTableSchemaDetailsAsync(
        KustoConfig config,
        ResolvedCluster cluster,
        string database,
        string tableName,
        bool refreshOfflineData,
        CancellationToken cancellationToken);
}

/// <summary>
/// User-authored notes, scoped globally or to a cluster, database, or table. Every access first
/// ensures notes stored by earlier versions in the schema cache have been migrated, so call
/// <see cref="ReadAsync"/> before rewriting or deleting schema cache entries.
/// </summary>
public interface INotesStore
{
    string NotesPath { get; }

    Task<NotesDocument> ReadAsync(KustoConfig config, CancellationToken cancellationToken);

    /// <summary>
    /// Guarantees legacy table notes in the schema cache have been moved into the notes store, and returns the
    /// notes. Throws a <see cref="UserFacingException"/> if they exist and can't be moved. Call this before deleting
    /// or rewriting schema-cache entries; <see cref="ReadAsync"/> is for display and may return a read-only view.
    /// </summary>
    Task<NotesDocument> EnsureMigratedAsync(KustoConfig config, CancellationToken cancellationToken);

    /// <summary>
    /// Runs <paramref name="update"/> against the latest document under an exclusive write lock and
    /// saves the result atomically. Exceptions thrown by <paramref name="update"/> abort the save.
    /// </summary>
    Task<T> UpdateAsync<T>(KustoConfig config, Func<NotesDocument, T> update, CancellationToken cancellationToken);
}

public interface ITableOfflineDataManager
{
    Task<CliOutput> ShowTableNotesAsync(
        KustoConfig config,
        string clusterUrl,
        string database,
        string tableName,
        int? noteId,
        CancellationToken cancellationToken);
    Task<CliOutput> AddTableNoteAsync(
        KustoConfig config,
        string clusterUrl,
        string database,
        string tableName,
        string note,
        CancellationToken cancellationToken);
    Task<CliOutput> DeleteTableNoteAsync(
        KustoConfig config,
        string clusterUrl,
        string database,
        string tableName,
        int noteId,
        CancellationToken cancellationToken);
    Task<CliOutput> ClearTableNotesAsync(
        KustoConfig config,
        string? clusterUrl,
        string? database,
        string? tableName,
        CancellationToken cancellationToken);
    Task<CliOutput> ExportOfflineDataAsync(
        KustoConfig config,
        string filePath,
        CancellationToken cancellationToken);
    Task<CliOutput> ImportOfflineDataAsync(
        KustoConfig config,
        string filePath,
        CancellationToken cancellationToken);
    Task<CliOutput> PurgeOfflineDataAsync(
        KustoConfig config,
        CancellationToken cancellationToken);
    Task<CliOutput> ClearOfflineDataAsync(
        KustoConfig config,
        string? clusterUrl,
        string? database,
        string? tableName,
        CancellationToken cancellationToken);
}

/// <summary>
/// Implements the <c>kusto notes</c> commands on top of <see cref="INotesStore"/>. Scopes passed in are
/// already resolved; callers decide whether configured defaults apply.
/// </summary>
public interface INotesManager
{
    Task<CliOutput> ListAsync(KustoConfig config, NotesListOptions options, CancellationToken cancellationToken);
    Task<CliOutput> ShowAsync(KustoConfig config, NoteScope scope, int? noteId, bool includeInherited, CancellationToken cancellationToken);
    Task<CliOutput> AddAsync(KustoConfig config, NoteScope scope, string text, CancellationToken cancellationToken);

    /// <summary>Saves a named KQL snippet for <c>kusto query --use</c>. Names are unique within a scope.</summary>
    Task<CliOutput> AddSnippetAsync(KustoConfig config, NoteScope scope, string name, string text, CancellationToken cancellationToken);

    /// <summary>Saves a named KQL snippet with an optional one-line <paramref name="description"/> of what it produces.</summary>
    Task<CliOutput> AddSnippetAsync(KustoConfig config, NoteScope scope, string name, string text, string? description, CancellationToken cancellationToken);
    Task<CliOutput> UpdateAsync(KustoConfig config, NoteReference reference, string text, CancellationToken cancellationToken);

    /// <summary>Replaces a note's text and/or, for KQL snippets, its description. Null leaves the value unchanged.</summary>
    Task<CliOutput> UpdateAsync(KustoConfig config, NoteReference reference, string? text, string? description, CancellationToken cancellationToken);
    Task<CliOutput> DeleteAsync(KustoConfig config, NoteReference reference, CancellationToken cancellationToken);

    /// <summary>Clears notes in <paramref name="scope"/> and its descendants, or every note when <paramref name="scope"/> is null.</summary>
    Task<CliOutput> ClearAsync(KustoConfig config, NoteScope? scope, bool force, CancellationToken cancellationToken);
    Task<CliOutput> PurgeAsync(KustoConfig config, string? clusterUrl, string? database, bool force, CancellationToken cancellationToken);
    Task<CliOutput> ExportAsync(KustoConfig config, string filePath, CancellationToken cancellationToken);
    Task<CliOutput> ImportAsync(KustoConfig config, string filePath, CancellationToken cancellationToken);
}

/// <summary>
/// Builds the bounded <c>kusto context</c> overview. Reads only local state (config, schema cache, notes).
/// </summary>
public interface IContextManager
{
    Task<CliOutput> BuildAsync(KustoConfig config, ContextOptions options, OutputFormat format, CancellationToken cancellationToken);
}

public interface IConfirmationPrompt
{
    Task<bool> ConfirmAsync(string prompt, CancellationToken cancellationToken);
}

public sealed class CliRuntime(
    ILoggerFactory loggerFactory,
    ILogger logger,
    HttpClient httpClient,
    IConfigStore configStore,
    IKustoConnectionResolver connectionResolver,
    IKustoService kustoService,
    IClusterAuthenticationService clusterAuthenticationService,
    ITableSchemaProvider tableSchemaProvider,
    ITableOfflineDataManager tableOfflineDataManager,
    INotesStore notesStore,
    INotesManager notesManager,
    IContextManager contextManager,
    IConfirmationPrompt confirmationPrompt,
    IOutputFormatter outputFormatter,
    params IDisposable[] additionalDisposables) : IDisposable
{
    public ILoggerFactory LoggerFactory { get; } = loggerFactory;
    public ILogger Logger { get; } = logger;
    public HttpClient HttpClient { get; } = httpClient;
    public IConfigStore ConfigStore { get; } = configStore;
    public IKustoConnectionResolver ConnectionResolver { get; } = connectionResolver;
    public IKustoService KustoService { get; } = kustoService;
    public IClusterAuthenticationService ClusterAuthenticationService { get; } = clusterAuthenticationService;
    public ITableSchemaProvider TableSchemaProvider { get; } = tableSchemaProvider;
    public ITableOfflineDataManager TableOfflineDataManager { get; } = tableOfflineDataManager;
    public INotesStore NotesStore { get; } = notesStore;
    public INotesManager NotesManager { get; } = notesManager;
    public IContextManager ContextManager { get; } = contextManager;
    public IConfirmationPrompt ConfirmationPrompt { get; } = confirmationPrompt;
    public IOutputFormatter OutputFormatter { get; } = outputFormatter;

    /// <summary>Hints to show on stderr after the command succeeds.</summary>
    public HintCollector Hints { get; init; } = new(null);

    internal HintEmitter? HintEmitter { get; init; }

    /// <summary>Interactive sign-in for named logins (<c>kusto auth</c>).</summary>
    internal ILoginAuthenticator? LoginAuthenticator { get; init; }

    internal ILoginAuthenticator RequireLoginAuthenticator() =>
        LoginAuthenticator ?? throw new InvalidOperationException("Login authentication isn't configured for this runtime.");

    private readonly IDisposable[] _additionalDisposables = additionalDisposables ?? [];

    public void Dispose()
    {
        foreach (var disposable in _additionalDisposables)
        {
            disposable.Dispose();
        }

        HttpClient.Dispose();
        LoggerFactory.Dispose();
    }
}

public enum OutputFormat
{
    Human,
    Json,
    Markdown,
    Csv
}
