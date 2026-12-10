using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;

namespace Kusto.Cli.Tests;

public sealed class ContextManagerTests : IDisposable
{
    private const string HelpUrl = "https://help.kusto.windows.net";
    private const string OtherUrl = "https://other.kusto.windows.net";

    private readonly string _root = NotesTestSupport.CreateTemporaryDirectory();
    private readonly KustoConfig _config;
    private readonly FileNotesStore _notesStore;
    private readonly OfflineTableDataStore _offlineStore;
    private readonly OutputFormatter _formatter = new();

    public ContextManagerTests()
    {
        _config = new KustoConfig
        {
            Clusters =
            [
                new KnownCluster { Name = "help", Url = HelpUrl },
                new KnownCluster
                {
                    Name = "other",
                    Url = OtherUrl,
                    Authentication = new ClusterAuthentication { Mode = ClusterAuthenticationModes.Wam }
                }
            ],
            DefaultClusterUrl = HelpUrl,
            DefaultDatabases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [HelpUrl] = "Samples" },
            SchemaCache = new SchemaCacheConfig { Path = Path.Combine(_root, "cache") }
        };
        _notesStore = NotesTestSupport.CreateStore(Path.Combine(_root, "notes.json"));
        _offlineStore = new OfflineTableDataStore(TestIsolation.CreateSchemaCacheResolver(), NullLogger<OfflineTableDataStore>.Instance);
    }

    public void Dispose() => NotesTestSupport.DeleteDirectory(_root);

    [Fact]
    public async Task BuildAsync_FreshInstall_ExplainsHowToGetStarted()
    {
        var output = await CreateManager().BuildAsync(new KustoConfig { SchemaCache = _config.SchemaCache }, new ContextOptions(), OutputFormat.Human, default);

        var text = _formatter.Format(output, OutputFormat.Human);
        Assert.Contains("No default cluster. Add one: kusto cluster add <name> <url> --use", text, StringComparison.Ordinal);
        Assert.Contains("No clusters are saved yet.", text, StringComparison.Ordinal);
        Assert.Contains("No notes are saved yet.", text, StringComparison.Ordinal);
        Assert.Contains("Next steps", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Output truncated", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BuildAsync_RendersSectionsInPriorityOrder()
    {
        await AddNoteAsync(NoteScope.Global, "Corp VPN required.\nSecond line.");
        await AddNoteAsync(NoteScope.ForCluster(OtherUrl), "Other cluster note");
        await AddNoteAsync(NoteScope.ForDatabase(HelpUrl, "Samples"), "Samples summary\nMore detail");
        await AddNoteAsync(NoteScope.ForTable(HelpUrl, "Samples", "StormEvents"), "Storm table note");

        var output = await CreateManager().BuildAsync(_config, new ContextOptions(), OutputFormat.Human, default);
        var text = _formatter.Format(output, OutputFormat.Human);

        var headings = new[] { "Defaults", "Global notes", "Clusters", "Databases", "Notes", "Next steps" };
        var positions = headings.Select(heading => text.IndexOf(Environment.NewLine + heading + Environment.NewLine, StringComparison.Ordinal)).ToList();
        Assert.All(positions, position => Assert.True(position >= 0));
        Assert.Equal(positions.Order(), positions);

        Assert.Contains("Cluster: help (https://help.kusto.windows.net)", text, StringComparison.Ordinal);
        Assert.Contains("    Second line.", text, StringComparison.Ordinal);
        Assert.Contains("other: https://other.kusto.windows.net (auth: wam; 1 note)", text, StringComparison.Ordinal);
        Assert.Contains("help/Samples (default; schema not cached; 2 notes; tables with notes: StormEvents (1))", text, StringComparison.Ordinal);
        Assert.Contains("help/Samples#1: Samples summary", text, StringComparison.Ordinal);
        Assert.DoesNotContain("More detail", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Output truncated", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BuildAsync_ListsSavedDashboardsAfterDatabases()
    {
        _config.Dashboards =
        [
            new KnownDashboard { Name = "buildout", Id = "8044f22a-9883-44c4-9c98-ee7ec3a30948", Title = "Feature buildout", Description = "UI delay trends" }
        ];

        var output = await CreateManager().BuildAsync(_config, new ContextOptions(), OutputFormat.Human, default);
        var text = _formatter.Format(output, OutputFormat.Human);

        Assert.True(text.IndexOf("Databases", StringComparison.Ordinal) < text.IndexOf("Dashboards", StringComparison.Ordinal));
        Assert.Contains(
            "buildout \"Feature buildout\" (https://dataexplorer.azure.com/dashboards/8044f22a-9883-44c4-9c98-ee7ec3a30948): UI delay trends",
            text,
            StringComparison.Ordinal);
        var result = Deserialize(await CreateManager().BuildAsync(_config, new ContextOptions(), OutputFormat.Json, default));
        Assert.Equal("buildout", Assert.Single(result.Dashboards).Name);
    }

    [Theory]
    [InlineData(OutputFormat.Human)]
    [InlineData(OutputFormat.Markdown)]
    [InlineData(OutputFormat.Json)]
    public async Task BuildAsync_KeepsRenderedOutputWithinBudget(OutputFormat format)
    {
        const int maxChars = 2_000;
        await SeedManyAsync();

        var output = await CreateManager().BuildAsync(_config, new ContextOptions(MaxChars: maxChars), format, default);
        var rendered = _formatter.Format(output, format);

        Assert.True(rendered.Length <= maxChars, $"Rendered {rendered.Length} chars.");
        if (format == OutputFormat.Json)
        {
            using var json = JsonDocument.Parse(rendered);
            Assert.True(json.RootElement.GetProperty("truncated").GetBoolean());
            Assert.True(json.RootElement.GetProperty("omitted").GetProperty("notes").GetInt32() > 0);
            Assert.True(json.RootElement.GetProperty("nextSteps").GetArrayLength() > 0);
        }
        else
        {
            Assert.Contains($"Output truncated to {maxChars} chars (", rendered, StringComparison.Ordinal);
            Assert.Contains("kusto notes show --cluster help --database Database00", rendered, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task BuildAsync_WhenTruncated_FillsHigherPrioritySectionsFirst()
    {
        await SeedManyAsync();

        var output = await CreateManager().BuildAsync(_config, new ContextOptions(MaxChars: 2_000), OutputFormat.Json, default);
        var result = Deserialize(output);

        Assert.Equal(2, result.GlobalNotes.Count);
        Assert.All(result.GlobalNotes, note => Assert.NotNull(note.Text));
        Assert.Equal(2, result.Clusters.Count);
        Assert.Empty(result.NotesIndex);
        Assert.Equal(40, result.Omitted.Notes);
    }

    [Fact]
    public async Task BuildAsync_WhenGlobalNotesExceedHalfTheBudget_ShowsSummariesAndPointer()
    {
        await AddNoteAsync(NoteScope.Global, "Global summary line\n" + new string('x', 700));
        await AddNoteAsync(NoteScope.Global, "Short global note");

        var output = await CreateManager().BuildAsync(_config, new ContextOptions(MaxChars: 1_200), OutputFormat.Human, default);
        var text = _formatter.Format(output, OutputFormat.Human);

        Assert.Contains("global#1: Global summary line", text, StringComparison.Ordinal);
        Assert.Contains("global#2: Short global note", text, StringComparison.Ordinal);
        Assert.Contains("Full text: kusto notes show --global", text, StringComparison.Ordinal);
        Assert.DoesNotContain("xxxx", text, StringComparison.Ordinal);
        Assert.Contains("(1 note shortened to summaries)", text, StringComparison.Ordinal);

        var json = Deserialize(await CreateManager().BuildAsync(_config, new ContextOptions(MaxChars: 1_200), OutputFormat.Json, default));
        Assert.True(json.GlobalNotesSummarized);
        Assert.True(json.Truncated);
        Assert.All(json.GlobalNotes, note => Assert.Null(note.Text));
    }

    [Fact]
    public async Task BuildAsync_WithFocus_ListsFocusFirstAndIncludesItsNotesInFull()
    {
        await AddNoteAsync(NoteScope.ForCluster(HelpUrl), "Help cluster\nCluster detail");
        await AddNoteAsync(NoteScope.ForDatabase(HelpUrl, "Samples"), "Samples summary\nDatabase detail");
        await AddNoteAsync(NoteScope.ForDatabase(HelpUrl, "Alpha"), "Alpha summary\nAlpha detail");
        await AddNoteAsync(NoteScope.ForTable(HelpUrl, "Samples", "StormEvents"), "Storm summary\nTable detail");
        await AddNoteAsync(NoteScope.ForDatabase(OtherUrl, "Zeta"), "Zeta summary\nZeta detail");

        var options = new ContextOptions(FocusClusterUrl: OtherUrl, FocusDatabase: "Zeta");
        var result = Deserialize(await CreateManager().BuildAsync(_config, options, OutputFormat.Json, default));

        Assert.Equal("other", result.Focus!.Cluster);
        Assert.Equal(["other", "help"], result.Clusters.Select(cluster => cluster.Label));
        Assert.Equal(["other/Zeta", "help/Alpha", "help/Samples"], result.Databases.Select(database => $"{database.Cluster}/{database.Database}"));
        Assert.Equal("Zeta summary\nZeta detail", Assert.Single(result.FocusedNotes).Text);
        Assert.Equal(["help#1", "help/Alpha#1", "help/Samples#1", "help/Samples/StormEvents#1"], result.NotesIndex.Select(note => note.Ref));
        Assert.All(result.NotesIndex, note => Assert.Null(note.Text));
        Assert.False(result.Truncated);
    }

    [Fact]
    public async Task BuildAsync_WithClusterAndDatabaseFocus_SummarizesTableNotes()
    {
        await AddNoteAsync(NoteScope.ForCluster(HelpUrl), "Help cluster\nCluster detail");
        await AddNoteAsync(NoteScope.ForDatabase(HelpUrl, "Samples"), "Samples summary\nDatabase detail");
        await AddNoteAsync(NoteScope.ForTable(HelpUrl, "Samples", "StormEvents"), "Storm summary\nTable detail");

        var options = new ContextOptions(FocusClusterUrl: HelpUrl, FocusDatabase: "samples");
        var output = await CreateManager().BuildAsync(_config, options, OutputFormat.Markdown, default);
        var text = _formatter.Format(output, OutputFormat.Markdown);

        Assert.Contains("## Notes for help/samples", text, StringComparison.Ordinal);
        Assert.Contains("  Cluster detail", text, StringComparison.Ordinal);
        Assert.Contains("  Database detail", text, StringComparison.Ordinal);
        Assert.Contains("- `help/Samples/StormEvents#1`: Storm summary", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Table detail", text, StringComparison.Ordinal);
        Assert.Contains("`kusto notes show --cluster help --database samples`", text, StringComparison.Ordinal);
        Assert.Equal([NoteScope.ForCluster(HelpUrl), NoteScope.ForDatabase(HelpUrl, "Samples")], output.NoteScopesSeen);
    }

    [Fact]
    public async Task BuildAsync_WithDatabaseOnlyFocus_MatchesAnyCluster()
    {
        await AddNoteAsync(NoteScope.ForCluster(HelpUrl), "Help cluster note");
        await AddNoteAsync(NoteScope.ForDatabase(HelpUrl, "Logs"), "Help logs");
        await AddNoteAsync(NoteScope.ForDatabase(OtherUrl, "Logs"), "Other logs");

        var result = Deserialize(await CreateManager().BuildAsync(_config, new ContextOptions(FocusDatabase: "Logs"), OutputFormat.Json, default));

        Assert.Equal(["help/Logs#1", "other/Logs#1"], result.FocusedNotes.Select(note => note.Ref));
        Assert.Equal(["help#1"], result.NotesIndex.Select(note => note.Ref));
    }

    [Fact]
    public async Task BuildAsync_IncludesDatabasesKnownFromTheSchemaCache()
    {
        await NotesTestSupport.WriteLegacyCacheEntryAsync(_config.SchemaCache.Path!, new DatabaseSchemaCacheEntry
        {
            ClusterUrl = OtherUrl,
            DatabaseName = "Cached",
            CachedAtUtc = new DateTimeOffset(2026, 11, 30, 8, 0, 0, TimeSpan.Zero),
            SchemaJson = NotesTestSupport.CreateSchemaJson("Cached", "A", "B", "C")
        });

        var result = Deserialize(await CreateManager().BuildAsync(_config, new ContextOptions(), OutputFormat.Json, default));

        var cached = Assert.Single(result.Databases, database => database.Database == "Cached");
        Assert.Equal(3, cached.CachedTables);
        Assert.Equal("other", cached.Cluster);
        Assert.Contains(result.Databases, database => database.Database == "Samples" && database.IsDefault && database.CachedTables is null);
    }

    [Fact]
    public async Task BuildAsync_RejectsTinyBudgets()
    {
        var exception = await Assert.ThrowsAsync<UserFacingException>(() =>
            CreateManager().BuildAsync(_config, new ContextOptions(MaxChars: 10), OutputFormat.Human, default));
        Assert.Contains("--max-chars", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_MakesNoNetworkOrAuthenticationCalls()
    {
        await AddNoteAsync(NoteScope.ForDatabase(HelpUrl, "Samples"), "Samples note");
        var throwingKusto = new ThrowingKustoService();
        var settingsResolver = TestIsolation.CreateSchemaCacheResolver();
        using var runtime = new CliRuntime(
            NullLoggerFactory.Instance,
            NullLogger.Instance,
            new HttpClient(new ThrowingHttpHandler()),
            new InMemoryConfigStore(_config),
            new KustoConnectionResolver(),
            throwingKusto,
            new ThrowingClusterAuthenticationService(),
            new TableSchemaProvider(throwingKusto, _offlineStore, _notesStore, settingsResolver, NullLogger<TableSchemaProvider>.Instance),
            new TableOfflineDataManager(throwingKusto, _offlineStore, _notesStore, NullLogger<TableOfflineDataManager>.Instance),
            _notesStore,
            new NotesManager(_notesStore, throwingKusto, new ThrowingPrompt(), TextWriter.Null, NullLogger<NotesManager>.Instance),
            CreateManager(),
            new ThrowingPrompt(),
            _formatter);

        var output = await ContextCommands.ExecuteAsync(runtime, "help", "Samples", ContextManager.DefaultMaxChars, OutputFormat.Json, default);

        var result = Deserialize(output);
        Assert.Equal("Samples note", Assert.Single(result.FocusedNotes).Text);
        Assert.True(runtime.Hints.ContextRunRecorded);
    }

    [Fact]
    public async Task BuildAsync_ListsSnippetsInTheirOwnSection()
    {
        await AddNoteAsync(NoteScope.ForDatabase(HelpUrl, "Samples"), "Samples summary");
        await _notesStore.UpdateAsync(_config, document => document.AddNoteIfMissing(
            NoteScope.ForDatabase(HelpUrl, "Samples"),
            new NoteEntry { Name = "stormStates", Kind = NoteKinds.Kql, Text = "// Distinct states\nlet stormStates = StormEvents | distinct State;" }), default);

        var output = await CreateManager().BuildAsync(_config, new ContextOptions(), OutputFormat.Human, default);
        var text = _formatter.Format(output, OutputFormat.Human);

        Assert.Contains(
            "KQL snippets (kusto query --use <name>)" + Environment.NewLine +
            "  stormStates (help/Samples#2): Distinct states" + Environment.NewLine +
            "    Run: kusto query --use stormStates --cluster https://help.kusto.windows.net --database Samples \"stormStates | take 10\"",
            text,
            StringComparison.Ordinal);
        Assert.Contains("  kusto query --use stormStates --cluster https://help.kusto.windows.net --database Samples \"stormStates | take 10\": Run KQL", text, StringComparison.Ordinal);
        Assert.DoesNotContain("help/Samples#2: ", text, StringComparison.Ordinal);

        var json = Deserialize(await CreateManager().BuildAsync(_config, new ContextOptions(), OutputFormat.Json, default));
        var snippet = Assert.Single(json.Snippets);
        Assert.Equal("stormStates", snippet.Name);
        Assert.Equal("database", snippet.Scope);
        Assert.DoesNotContain(json.NotesIndex, note => note.Kind == NoteKinds.Kql);
    }

    [Fact]
    public async Task BuildAsync_NextStepsTargetTheNotedDatabaseAndPairSnippetsWithTheirOwnScope()
    {
        const string unsavedUrl = "https://samples.westus.kusto.windows.net";
        await AddNoteAsync(NoteScope.ForDatabase(unsavedUrl, "Logs"), "Prefer the Events table.");
        await _notesStore.UpdateAsync(_config, document => document.AddNoteIfMissing(
            NoteScope.ForDatabase(OtherUrl, "Zeta"),
            new NoteEntry { Name = "zetaEvents", Kind = NoteKinds.Kql, Text = "let zetaEvents = Events;" }), default);

        var result = Deserialize(await CreateManager().BuildAsync(_config, new ContextOptions(), OutputFormat.Json, default));
        var commands = result.NextSteps.Select(step => step.Command).ToList();

        // Default help/Samples has no notes, so the noted databases win; the snippet keeps its own scope.
        Assert.Contains(commands, command => command.StartsWith("kusto notes show --cluster ", StringComparison.Ordinal) && !command.Contains("Samples", StringComparison.Ordinal));
        Assert.Contains("kusto query --use zetaEvents --cluster https://other.kusto.windows.net --database Zeta \"zetaEvents | take 10\"", commands);
        Assert.DoesNotContain(commands, command => command.Contains("--use", StringComparison.Ordinal) && command.Contains("Samples", StringComparison.Ordinal));

        // Every printed cluster label resolves for --cluster.
        foreach (var label in result.Databases.Select(database => database.Cluster))
        {
            Assert.NotNull(new KustoConnectionResolver().ResolveCluster(_config, label).Url);
        }
    }

    [Fact]
    public async Task BuildAsync_NextStepsPreferTheDefaultDatabaseWhenItHasNotes()
    {
        await AddNoteAsync(NoteScope.ForDatabase(OtherUrl, "Zeta"), "Zeta one");
        await AddNoteAsync(NoteScope.ForTable(OtherUrl, "Zeta", "T"), "Zeta two");
        await AddNoteAsync(NoteScope.ForDatabase(HelpUrl, "Samples"), "Samples note");

        var result = Deserialize(await CreateManager().BuildAsync(_config, new ContextOptions(), OutputFormat.Json, default));

        Assert.Contains("kusto notes show --cluster help --database Samples", result.NextSteps.Select(step => step.Command));
    }

    private ContextManager CreateManager()
        => new(_notesStore, _offlineStore, _formatter, NullLogger<ContextManager>.Instance);

    private Task AddNoteAsync(NoteScope scope, string text)
        => _notesStore.UpdateAsync(_config, document => document.AddNoteIfMissing(scope, new NoteEntry { Text = text }), default);

    private async Task SeedManyAsync()
    {
        await AddNoteAsync(NoteScope.Global, "Corp VPN required for telemetry clusters.");
        await AddNoteAsync(NoteScope.Global, "Prefer DevDeviceId over MacAddressHash.");
        for (var i = 0; i < 40; i++)
        {
            await AddNoteAsync(
                NoteScope.ForTable(HelpUrl, $"Database{i:D2}", $"Table{i:D2}"),
                $"Table note {i:D2} with a reasonably long summary line to use some budget\nDetail line {i}");
        }
    }

    private ContextResult Deserialize(CliOutput output)
        => JsonSerializer.Deserialize(_formatter.Format(output, OutputFormat.Json), KustoJsonSerializerContext.Default.ContextResult)!;

    private sealed class InMemoryConfigStore(KustoConfig config) : IConfigStore
    {
        public Task<KustoConfig> LoadAsync(CancellationToken cancellationToken) => Task.FromResult(config);

        public Task SaveAsync(KustoConfig config, CancellationToken cancellationToken)
            => throw new InvalidOperationException("context must not write config.");
    }

    private sealed class ThrowingKustoService : IKustoService
    {
        public Task<TabularData> ExecuteManagementCommandAsync(ResolvedCluster cluster, string? database, string command, IReadOnlyDictionary<string, string>? queryParameters, CancellationToken cancellationToken)
            => throw new InvalidOperationException("context must not call Kusto.");

        public Task<QueryExecutionResult> ExecuteQueryAsync(ResolvedCluster cluster, string database, string query, bool includeStatistics, CancellationToken cancellationToken)
            => throw new InvalidOperationException("context must not call Kusto.");
    }

    private sealed class ThrowingClusterAuthenticationService : IClusterAuthenticationService
    {
        public Task LoginAsync(ResolvedCluster cluster, CancellationToken cancellationToken)
            => throw new InvalidOperationException("context must not authenticate.");

        public Task<bool> LogoutAsync(ResolvedCluster cluster, CancellationToken cancellationToken)
            => throw new InvalidOperationException("context must not authenticate.");
    }

    private sealed class ThrowingHttpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new InvalidOperationException("context must not make HTTP requests.");
    }

    private sealed class ThrowingPrompt : IConfirmationPrompt
    {
        public Task<bool> ConfirmAsync(string prompt, CancellationToken cancellationToken)
            => throw new InvalidOperationException("context must not prompt.");
    }
}
