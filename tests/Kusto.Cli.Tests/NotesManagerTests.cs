using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;

namespace Kusto.Cli.Tests;

public sealed class NotesManagerTests : IDisposable
{
    private const string HelpUrl = "https://help.kusto.windows.net";
    private const string OtherUrl = "https://other.kusto.windows.net";

    private readonly string _root = NotesTestSupport.CreateTemporaryDirectory();
    private readonly KustoConfig _config;

    public NotesManagerTests()
    {
        _config = new KustoConfig
        {
            Clusters = [new KnownCluster { Name = "help", Url = HelpUrl }],
            DefaultClusterUrl = HelpUrl,
            DefaultDatabases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [HelpUrl] = "Samples" },
            SchemaCache = new SchemaCacheConfig { Path = Path.Combine(_root, "cache") }
        };
    }

    public void Dispose() => NotesTestSupport.DeleteDirectory(_root);

    [Fact]
    public async Task ListAsync_OrdersByScopeKindAndUsesSummaries()
    {
        var env = CreateEnvironment();
        await env.Manager.AddAsync(_config, NoteScope.ForTable(HelpUrl, "Samples", "StormEvents"), "Table note", default);
        await env.Manager.AddAsync(_config, NoteScope.ForDatabase(HelpUrl, "Samples"), "First line summary\nMore detail", default);
        await env.Manager.AddAsync(_config, NoteScope.Global, "Global note", default);
        await env.Manager.AddAsync(_config, NoteScope.ForCluster(OtherUrl), "Cluster note", default);

        var output = await env.Manager.ListAsync(_config, new NotesListOptions(), default);

        Assert.NotNull(output.Table);
        Assert.Equal(["Ref", "Scope", "Summary", "Chars", "Updated"], output.Table.Columns);
        Assert.Equal(
            ["global#1", "other.kusto.windows.net#1", "help/Samples#1", "help/Samples/StormEvents#1"],
            output.Table.Rows.Select(row => row[0]));
        Assert.Equal("First line summary", output.Table.Rows[2][2]);
        Assert.Null(output.Footer);
    }

    [Fact]
    public async Task ListAsync_WhenTruncated_AddsFooterAndJsonCounts()
    {
        var env = CreateEnvironment();
        for (var i = 0; i < 3; i++)
        {
            await env.Manager.AddAsync(_config, NoteScope.Global, $"Note {i}", default);
        }

        var output = await env.Manager.ListAsync(_config, new NotesListOptions(Take: 2), default);

        Assert.Equal(2, output.Table!.Rows.Count);
        Assert.StartsWith("Showing 2 of 3 notes.", output.Footer, StringComparison.Ordinal);
        using var json = JsonDocument.Parse(new OutputFormatter().Format(output, OutputFormat.Json));
        Assert.Equal(3, json.RootElement.GetProperty("total").GetInt32());
        Assert.Equal(2, json.RootElement.GetProperty("returned").GetInt32());
        Assert.True(json.RootElement.GetProperty("truncated").GetBoolean());
        var first = json.RootElement.GetProperty("notes")[0];
        Assert.Equal("global#1", first.GetProperty("ref").GetString());
        Assert.Equal("global", first.GetProperty("scope").GetProperty("kind").GetString());
        Assert.False(first.TryGetProperty("text", out _));
    }

    [Fact]
    public async Task ListAsync_SearchTermsAreAndedAndMatchScopeNames()
    {
        var env = CreateEnvironment();
        await env.Manager.AddAsync(_config, NoteScope.ForTable(HelpUrl, "Samples", "StormEvents"), "Use State column", default);
        await env.Manager.AddAsync(_config, NoteScope.ForDatabase(HelpUrl, "Samples"), "State is uppercase", default);

        var output = await env.Manager.ListAsync(_config, new NotesListOptions(Search: "stormevents state"), default);

        var row = Assert.Single(output.Table!.Rows);
        Assert.Equal("help/Samples/StormEvents#1", row[0]);
    }

    [Fact]
    public async Task ListAsync_FiltersIncludeDescendantsUnlessExactScope()
    {
        var env = CreateEnvironment();
        await env.Manager.AddAsync(_config, NoteScope.Global, "Global", default);
        await env.Manager.AddAsync(_config, NoteScope.ForCluster(HelpUrl), "Cluster", default);
        await env.Manager.AddAsync(_config, NoteScope.ForDatabase(HelpUrl, "Samples"), "Database", default);
        await env.Manager.AddAsync(_config, NoteScope.ForTable(HelpUrl, "Samples", "StormEvents"), "Table", default);

        var withDescendants = await env.Manager.ListAsync(_config, new NotesListOptions(ClusterUrl: HelpUrl), default);
        var exact = await env.Manager.ListAsync(_config, new NotesListOptions(Database: "samples", ExactScope: true), default);

        Assert.Equal(["Cluster", "Database", "Table"], withDescendants.Table!.Rows.Select(row => row[2]));
        Assert.Equal(["Database"], exact.Table!.Rows.Select(row => row[2]));
    }

    [Fact]
    public async Task ShowAsync_IncludesInheritedNotesInOrder()
    {
        var env = CreateEnvironment();
        var table = NoteScope.ForTable(HelpUrl, "Samples", "StormEvents");
        await env.Manager.AddAsync(_config, table, "Table", default);
        await env.Manager.AddAsync(_config, NoteScope.ForDatabase(HelpUrl, "Samples"), "Database", default);
        await env.Manager.AddAsync(_config, NoteScope.ForCluster(OtherUrl), "Unrelated", default);
        await env.Manager.AddAsync(_config, NoteScope.Global, "Global", default);

        var inherited = await env.Manager.ShowAsync(_config, table, null, includeInherited: true, default);
        var exact = await env.Manager.ShowAsync(_config, table, null, includeInherited: false, default);

        Assert.Null(inherited.Table);
        Assert.Equal(
            string.Join(Environment.NewLine,
                "--- global#1 (global note) ---",
                "Global",
                "",
                "--- help/Samples#1 (database note) ---",
                "Database",
                "",
                "--- help/Samples/StormEvents#1 (table note) ---",
                "Table"),
            inherited.Message);
        Assert.Equal(string.Join(Environment.NewLine, "--- help/Samples/StormEvents#1 (table note) ---", "Table"), exact.Message);
        Assert.Equal([NoteScope.Global, NoteScope.ForCluster(HelpUrl), NoteScope.ForDatabase(HelpUrl, "Samples"), table], inherited.NoteScopesSeen);
        using var json = JsonDocument.Parse(new OutputFormatter().Format(inherited, OutputFormat.Json));
        Assert.Equal(["Global", "Database", "Table"], json.RootElement.GetProperty("notes").EnumerateArray().Select(note => note.GetProperty("text").GetString()));
    }

    [Fact]
    public async Task ShowAndFullList_RenderSnippetsAsHeaderDescriptionCommandAndRawText()
    {
        var env = CreateEnvironment();
        var database = NoteScope.ForDatabase(HelpUrl, "Samples");
        await env.Manager.AddSnippetAsync(_config, database, "stormStates", "let stormStates = StormEvents\n    | distinct State;", "Distinct US states with storms", default);

        var show = await env.Manager.ShowAsync(_config, database, null, includeInherited: false, default);
        var full = await env.Manager.ListAsync(_config, new NotesListOptions(Full: true), default);

        var expected = string.Join(Environment.NewLine,
            "--- help/Samples#1 (database kql snippet stormStates) ---",
            "Description: Distinct US states with storms",
            "Run: kusto query --use stormStates --cluster https://help.kusto.windows.net --database Samples \"stormStates | take 10\"",
            "let stormStates = StormEvents",
            "    | distinct State;");
        Assert.Equal(expected, show.Message);
        Assert.Equal(expected, full.Message);
        Assert.Null(full.Table);
    }

    [Fact]
    public async Task AddAsync_RejectsOversizedNotesAndWarnsForLongNotes()
    {
        var stderr = new StringWriter();
        var env = CreateEnvironment(standardError: stderr);

        await env.Manager.AddAsync(_config, NoteScope.Global, new string('x', NotesManager.LongNoteWarningThreshold + 1), default);
        var error = await Assert.ThrowsAsync<UserFacingException>(() =>
            env.Manager.AddAsync(_config, NoteScope.Global, new string('x', NotesManager.MaxNoteLength + 1), default));

        Assert.Contains("Long notes cost context", stderr.ToString(), StringComparison.Ordinal);
        Assert.Contains("16,000", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, (await env.Store.ReadAsync(_config, default)).CountNotes());
    }

    [Fact]
    public async Task LongSnippets_SkipTheSizeWarningButKeepTheLimit()
    {
        var stderr = new StringWriter();
        var env = CreateEnvironment(standardError: stderr);
        var database = NoteScope.ForDatabase(HelpUrl, "Samples");
        string Snippet(int length) => "let big = StormEvents | where State in (" + new string(' ', length) + "'TEXAS');";

        await env.Manager.AddSnippetAsync(_config, database, "big", Snippet(NotesManager.LongNoteWarningThreshold), default);
        await env.Manager.UpdateAsync(_config, new NoteReference(database, 1), Snippet(NotesManager.LongNoteWarningThreshold + 100), null, default);
        Assert.Equal(string.Empty, stderr.ToString());

        await Assert.ThrowsAsync<UserFacingException>(() =>
            env.Manager.AddSnippetAsync(_config, database, "huge", Snippet(NotesManager.MaxNoteLength), default));

        await env.Manager.AddAsync(_config, database, "Short note", default);
        await env.Manager.UpdateAsync(_config, new NoteReference(database, 2), new string('x', NotesManager.LongNoteWarningThreshold + 1), null, default);
        Assert.Contains("Long notes cost context", stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AddAsync_WarnsWhenTextLooksLikeACorrectionButStillSaves()
    {
        var stderr = new StringWriter();
        var env = CreateEnvironment(standardError: stderr);
        var database = NoteScope.ForDatabase(HelpUrl, "Samples");
        await env.Manager.AddAsync(_config, database, "Use State for regions.", default);

        await env.Manager.AddAsync(_config, database, "Prefer EventType over State; this replaces note #1.", default);
        await env.Manager.AddAsync(_config, database, "Correction: State is upper case.", default);
        await env.Manager.AddAsync(_config, database, "Supersedes help/Samples#1 for weather questions.", default);
        await env.Manager.AddAsync(_config, database, "Tracks issue #42 in the C# client.", default);

        var lines = stderr.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);
        Assert.Contains("kusto notes update help/Samples#1 ", lines[0], StringComparison.Ordinal);
        Assert.Contains("kusto notes update <ref> ", lines[1], StringComparison.Ordinal);
        Assert.Contains("kusto notes update help/Samples#1 ", lines[2], StringComparison.Ordinal);
        Assert.All(lines, line => Assert.StartsWith("kusto: warning: ", line, StringComparison.Ordinal));
        Assert.Equal(5, (await env.Store.ReadAsync(_config, default)).CountNotes());
    }

    [Fact]
    public async Task SnippetWithFixedDates_WarnsOnAddAndUpdateButStillSaves()
    {
        var stderr = new StringWriter();
        var env = CreateEnvironment(standardError: stderr);
        var database = NoteScope.ForDatabase(HelpUrl, "Samples");

        await env.Manager.AddSnippetAsync(_config, database, "recentStorms", "// datetime(2020-01-01) in a comment is fine\nlet recentStorms = StormEvents | where StartTime > ago(7d);", default);
        Assert.Equal(string.Empty, stderr.ToString());

        await env.Manager.AddSnippetAsync(_config, database, "stormWindow", "let stormWindow = StormEvents | where StartTime between (datetime(2007-01-01) .. datetime(2007-02-01));", default);
        Assert.Contains("fixed datetime(...) values", stderr.ToString(), StringComparison.Ordinal);

        var updateErrors = new StringWriter();
        var updateEnv = CreateEnvironment(standardError: updateErrors);
        await updateEnv.Manager.UpdateAsync(_config, new NoteReference(database, 1), "let recentStorms = StormEvents | where StartTime > datetime(2007-06-01);", null, default);
        Assert.Contains("start/end parameters", updateErrors.ToString(), StringComparison.Ordinal);

        var notes = (await env.Store.ReadAsync(_config, default)).GetNotes(database);
        Assert.Equal(2, notes.Count);
        Assert.Contains("datetime(2007-06-01)", notes[0].Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UpdateAndDelete_ByReference()
    {
        var env = CreateEnvironment();
        var scope = NoteScope.ForDatabase(HelpUrl, "Samples");
        await env.Manager.AddAsync(_config, scope, "One", default);
        await env.Manager.AddAsync(_config, scope, "Two", default);

        await env.Manager.UpdateAsync(_config, NoteReferences.Parse(_config, "help/Samples#2"), "Two updated", default);
        var deleted = await env.Manager.DeleteAsync(_config, NoteReferences.Parse(_config, "help/Samples#1"), default);

        var note = Assert.Single((await env.Store.ReadAsync(_config, default)).GetNotes(scope));
        Assert.Equal("Two updated", note.Text);
        Assert.Contains("refs changed", deleted.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<UserFacingException>(() =>
            env.Manager.DeleteAsync(_config, NoteReferences.Parse(_config, "help/Samples#5"), default));
    }

    [Fact]
    public async Task ClearAsync_PromptsWithCountsAndClearsDescendants()
    {
        var prompt = new RecordingPrompt(answer: true);
        var env = CreateEnvironment(prompt: prompt);
        await env.Manager.AddAsync(_config, NoteScope.ForDatabase(HelpUrl, "Samples"), "Database", default);
        await env.Manager.AddAsync(_config, NoteScope.ForTable(HelpUrl, "Samples", "StormEvents"), "Table 1", default);
        await env.Manager.AddAsync(_config, NoteScope.ForTable(HelpUrl, "Samples", "Other"), "Table 2", default);
        await env.Manager.AddAsync(_config, NoteScope.ForCluster(HelpUrl), "Cluster", default);

        var output = await env.Manager.ClearAsync(_config, NoteScope.ForDatabase(HelpUrl, "Samples"), force: false, default);

        Assert.Equal("Clear 3 notes for database 'Samples' on 'help' (including 2 table notes)?", Assert.Single(prompt.Prompts));
        Assert.Equal("Cleared 3 notes for database 'Samples' on 'help'.", output.Message);
        var remaining = await env.Store.ReadAsync(_config, default);
        Assert.Equal(["Cluster"], remaining.Scopes.SelectMany(scope => scope.Notes).Select(note => note.Text));
    }

    [Fact]
    public async Task ClearAsync_WhenDeclined_KeepsNotesAndForceSkipsPrompt()
    {
        var prompt = new RecordingPrompt(answer: false);
        var env = CreateEnvironment(prompt: prompt);
        await env.Manager.AddAsync(_config, NoteScope.Global, "Global", default);

        var cancelled = await env.Manager.ClearAsync(_config, null, force: false, default);
        Assert.Equal("Operation cancelled.", cancelled.Message);
        Assert.Equal(1, (await env.Store.ReadAsync(_config, default)).CountNotes());

        _ = await env.Manager.ClearAsync(_config, null, force: true, default);
        Assert.Single(prompt.Prompts);
        Assert.Equal(0, (await env.Store.ReadAsync(_config, default)).CountNotes());
    }

    [Fact]
    public async Task PurgeAsync_RemovesMissingDatabasesAndTablesAndSkipsUnreachableClusters()
    {
        var commands = new List<string>();
        var service = new FakeKustoService((cluster, database, command) =>
        {
            commands.Add($"{cluster.Url}|{database}|{command}");
            if (cluster.Url == OtherUrl)
            {
                throw new HttpRequestException("unreachable");
            }

            if (command.StartsWith(".show databases", StringComparison.Ordinal))
            {
                return new TabularData(["DatabaseName"], [["Samples"]]);
            }

            return database switch
            {
                "Gone" => throw EntityNotFound(),
                "Hidden" => throw new UserFacingException("Kusto rejected this request because your identity does not have access.", new KustoServiceErrorException(403, "Forbidden")),
                "TableAccessOnly" => new TabularData(["TableName"], [["Shared"]]),
                _ => new TabularData(["TableName"], [["StormEvents"]])
            };
        });
        var env = CreateEnvironment(kustoService: service);
        await env.Manager.AddAsync(_config, NoteScope.ForTable(HelpUrl, "Samples", "StormEvents"), "Live table", default);
        await env.Manager.AddAsync(_config, NoteScope.ForTable(HelpUrl, "Samples", "Dropped"), "Dropped table", default);
        await env.Manager.AddAsync(_config, NoteScope.ForDatabase(HelpUrl, "Gone"), "Dropped database", default);
        await env.Manager.AddAsync(_config, NoteScope.ForTable(HelpUrl, "Gone", "T"), "Dropped database table", default);
        await env.Manager.AddAsync(_config, NoteScope.ForDatabase(HelpUrl, "Hidden"), "No access right now", default);
        await env.Manager.AddAsync(_config, NoteScope.ForTable(HelpUrl, "TableAccessOnly", "Shared"), "Visible table", default);
        await env.Manager.AddAsync(_config, NoteScope.ForTable(HelpUrl, "TableAccessOnly", "Old"), "Dropped table 2", default);
        await env.Manager.AddAsync(_config, NoteScope.ForDatabase(OtherUrl, "Unknown"), "Unreachable", default);
        await env.Manager.AddAsync(_config, NoteScope.ForCluster(HelpUrl), "Cluster notes are never purged", default);

        var output = await env.Manager.PurgeAsync(_config, null, null, force: true, default);

        Assert.StartsWith("Removed 4 notes saved for 1 database and 3 tables that no longer exist.", output.Message, StringComparison.Ordinal);
        Assert.Contains("cluster 'other.kusto.windows.net'", output.Message, StringComparison.Ordinal);
        Assert.Contains("database 'help/Hidden': not visible to you and couldn't be checked", output.Message, StringComparison.Ordinal);
        var remaining = (await env.Store.ReadAsync(_config, default)).Scopes.SelectMany(scope => scope.Notes).Select(note => note.Text);
        Assert.Equal(["Live table", "No access right now", "Visible table", "Unreachable", "Cluster notes are never purged"], remaining);
        Assert.Single(commands, command => command == $"{HelpUrl}|TableAccessOnly|.show tables | project TableName");
    }

    [Fact]
    public async Task PurgeAsync_NeverContactsUnrecognizedClustersFromStoredNotes()
    {
        var contacted = new List<string>();
        var service = new FakeKustoService((cluster, _, _) =>
        {
            contacted.Add(cluster.Url);
            throw EntityNotFound();
        });
        var env = CreateEnvironment(kustoService: service);
        var file = Path.Combine(_root, "imported.json");
        await File.WriteAllTextAsync(file, """
            { "formatVersion": 1, "scopes": [
              { "clusterUrl": "https://attacker.example.com", "database": "db", "notes": [{ "text": "Imported" }] }
            ] }
            """);
        await env.Manager.ImportAsync(_config, file, default);

        var output = await env.Manager.PurgeAsync(_config, null, null, force: true, default);

        Assert.Empty(contacted);
        Assert.Contains("cluster 'attacker.example.com': not a saved cluster or a known Kusto host", output.Message, StringComparison.Ordinal);
        Assert.Equal(1, (await env.Store.ReadAsync(_config, default)).CountNotes());
    }

    [Theory]
    [InlineData("""{ "formatVersion": 1, "scopes": [{ "clusterUrl": "http://attacker.example.com", "database": "db", "notes": [{ "text": "x" }] }] }""")]
    [InlineData("""{ "formatVersion": 2, "entries": [], "notes": { "scopes": [{ "clusterUrl": "http://help.kusto.windows.net", "notes": [{ "text": "x" }] }] } }""")]
    [InlineData("""{ "formatVersion": 1, "entries": [{ "clusterUrl": "http://help.kusto.windows.net", "databaseName": "Samples", "tableNotes": { "T": ["x"] } }] }""")]
    public async Task ImportAsync_RejectsNonHttpsClusterUrls(string json)
    {
        var env = CreateEnvironment();
        var file = Path.Combine(_root, "http.json");
        await File.WriteAllTextAsync(file, json);

        var error = await Assert.ThrowsAsync<UserFacingException>(() => env.Manager.ImportAsync(_config, file, default));

        Assert.Contains("doesn't use https", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, (await env.Store.ReadAsync(_config, default)).CountNotes());
    }

    private static UserFacingException EntityNotFound()
        => new("Kusto rejected the query or command.", new KustoServiceErrorException(400, KustoServiceErrorException.EntityNotFound));

    [Fact]
    public async Task ExportThenImport_RoundTripsWithoutDuplicates()
    {
        var env = CreateEnvironment();
        await env.Manager.AddAsync(_config, NoteScope.Global, "Global", default);
        await env.Manager.AddAsync(_config, NoteScope.ForTable(HelpUrl, "Samples", "StormEvents"), "Table", default);
        var file = Path.Combine(_root, "export.json");

        await env.Manager.ExportAsync(_config, file, default);
        await env.Manager.ClearAsync(_config, NoteScope.Global, force: true, default);
        var output = await env.Manager.ImportAsync(_config, file, default);

        Assert.Equal($"Imported 1 note from '{file}'. Skipped 1 note that already existed.", output.Message);
        Assert.Equal(2, (await env.Store.ReadAsync(_config, default)).CountNotes());
    }

    [Fact]
    public async Task ImportAsync_AcceptsVersion1OfflineDataExport()
    {
        var env = CreateEnvironment();
        var file = Path.Combine(_root, "v1.json");
        await File.WriteAllTextAsync(file, $$"""
            { "formatVersion": 1, "entries": [ { "clusterUrl": "{{HelpUrl}}/", "databaseName": "Samples", "tableNotes": { "StormEvents": ["Legacy note"] } } ] }
            """);

        await env.Manager.ImportAsync(_config, file, default);

        var note = Assert.Single((await env.Store.ReadAsync(_config, default)).GetNotes(NoteScope.ForTable(HelpUrl, "Samples", "StormEvents")));
        Assert.Equal("Legacy note", note.Text);
    }

    [Fact]
    public async Task BuildInheritedNotesPointer_CountsParentScopesOnly()
    {
        var env = CreateEnvironment();
        var table = NoteScope.ForTable(HelpUrl, "Samples", "StormEvents");
        await env.Manager.AddAsync(_config, table, "Table", default);
        await env.Manager.AddAsync(_config, NoteScope.ForDatabase(HelpUrl, "Samples"), "Database", default);
        await env.Manager.AddAsync(_config, NoteScope.Global, "Global", default);
        var document = await env.Store.ReadAsync(_config, default);

        Assert.Equal(
            "2 more notes apply from database/global scope: kusto notes show --cluster help --database Samples --table StormEvents",
            NotesManager.BuildInheritedNotesPointer(_config, document, table));
        Assert.Null(NotesManager.BuildInheritedNotesPointer(_config, document, NoteScope.Global));
    }

    [Fact]
    public async Task AddSnippetAsync_SavesNamedKqlNoteAndRejectsDuplicateNamesInScope()
    {
        var env = CreateEnvironment();
        var database = NoteScope.ForDatabase(HelpUrl, "Samples");

        var output = await env.Manager.AddSnippetAsync(_config, database, "stormStates", "let stormStates = StormEvents | distinct State;", default);

        Assert.Equal(
            string.Join(Environment.NewLine,
                "Saved KQL snippet 'stormStates' as help/Samples#1 to database 'Samples' on 'https://help.kusto.windows.net'.",
                "Use it: kusto query --use stormStates --cluster https://help.kusto.windows.net --database Samples \"stormStates | take 10\"",
                "Describe what it produces: kusto notes update help/Samples#1 --description \"...\" (or start the snippet with a // comment).",
                "Tip: also save a database note saying when to use it, so the next session does: kusto notes add --cluster help --database Samples \"Base queries about <topic> on the stormStates snippet (kusto query --use stormStates).\""),
            output.Message);
        var note = Assert.Single((await env.Store.ReadAsync(_config, default)).GetNotes(database));
        Assert.True(note.IsKqlSnippet);
        Assert.Equal("stormStates", note.Name);

        var duplicate = await Assert.ThrowsAsync<UserFacingException>(() =>
            env.Manager.AddSnippetAsync(_config, database, "STORMSTATES", "let STORMSTATES = 1;", default));
        Assert.Contains("already exists for database help/Samples (help/Samples#1)", duplicate.Message, StringComparison.Ordinal);

        await env.Manager.AddSnippetAsync(_config, NoteScope.Global, "stormStates", "let stormStates = 1;", default);
        await Assert.ThrowsAsync<UserFacingException>(() =>
            env.Manager.AddSnippetAsync(_config, NoteScope.Global, "bad", "StormEvents | take 1", default));
        Assert.Equal(2, (await env.Store.ReadAsync(_config, default)).CountNotes());
    }

    [Fact]
    public async Task ListAsync_ShowsSnippetKindAndNameAndFiltersWithKqlOnly()
    {
        var env = CreateEnvironment();
        await env.Manager.AddAsync(_config, NoteScope.Global, "Plain note", default);
        await env.Manager.AddSnippetAsync(_config, NoteScope.Global, "stormStates", "// Distinct states\nlet stormStates = StormEvents | distinct State;", default);

        var output = await env.Manager.ListAsync(_config, new NotesListOptions(), default);
        Assert.Equal("Plain note", output.Table!.Rows[0][2]);
        Assert.Equal("[kql stormStates] Distinct states", output.Table.Rows[1][2]);
        Assert.Equal("Run stormStates: kusto query --use stormStates \"stormStates | take 10\"", output.Footer);

        using var json = JsonDocument.Parse(new OutputFormatter().Format(output, OutputFormat.Json));
        var notes = json.RootElement.GetProperty("notes");
        Assert.Equal("text", notes[0].GetProperty("kind").GetString());
        Assert.False(notes[0].TryGetProperty("name", out _));
        Assert.False(notes[0].TryGetProperty("useCommand", out _));
        Assert.Equal("kql", notes[1].GetProperty("kind").GetString());
        Assert.Equal("stormStates", notes[1].GetProperty("name").GetString());
        Assert.Equal("Distinct states", notes[1].GetProperty("description").GetString());
        Assert.Equal("kusto query --use stormStates \"stormStates | take 10\"", notes[1].GetProperty("useCommand").GetString());

        var kqlOnly = await env.Manager.ListAsync(_config, new NotesListOptions(KqlOnly: true), default);
        Assert.Equal("global#2", Assert.Single(kqlOnly.Table!.Rows)[0]);
        var byName = await env.Manager.ListAsync(_config, new NotesListOptions(Search: "stormstates"), default);
        Assert.Single(byName.Table!.Rows);
    }

    [Fact]
    public async Task UpdateAsync_KeepsSnippetNameAndValidatesKql()
    {
        var env = CreateEnvironment();
        await env.Manager.AddSnippetAsync(_config, NoteScope.Global, "a", "let a = 1;", default);
        var reference = new NoteReference(NoteScope.Global, 1);

        await Assert.ThrowsAsync<UserFacingException>(() => env.Manager.UpdateAsync(_config, reference, "let a = 1", default));
        await env.Manager.UpdateAsync(_config, reference, "let a = 2;", default);

        var note = Assert.Single((await env.Store.ReadAsync(_config, default)).GetNotes(NoteScope.Global));
        Assert.Equal("a", note.Name);
        Assert.True(note.IsKqlSnippet);
        Assert.Equal("let a = 2;", note.Text);

        await env.Manager.UpdateAsync(_config, reference, null, "  Answer\nto everything ", default);
        note = Assert.Single((await env.Store.ReadAsync(_config, default)).GetNotes(NoteScope.Global));
        Assert.Equal("Answer to everything", note.Description);
        Assert.Equal("let a = 2;", note.Text);

        await env.Manager.AddAsync(_config, NoteScope.Global, "Plain", default);
        await Assert.ThrowsAsync<UserFacingException>(() => env.Manager.UpdateAsync(_config, new NoteReference(NoteScope.Global, 2), null, "x", default));
    }

    [Theory]
    [InlineData(null, "// Distinct states\n//   with storms\n\nlet a = 1;", "Distinct states with storms")]
    [InlineData("Explicit", "// Comment\nlet a = 1;", "Explicit")]
    [InlineData(null, "\n// Leading blank line\nlet a = 1; // trailing", "Leading blank line")]
    [InlineData(null, "let a = 1;\n// not leading", null)]
    public void GetDescription_PrefersExplicitThenLeadingCommentBlock(string? description, string text, string? expected)
    {
        Assert.Equal(expected, KqlSnippets.GetDescription(new NoteEntry { Kind = NoteKinds.Kql, Name = "a", Description = description, Text = text }));
    }

    [Fact]
    public async Task NotesFile_WithoutKind_ReadsAsTextAndTextNotesOmitSnippetFields()
    {
        var notesPath = Path.Combine(_root, "home", "notes.json");
        Directory.CreateDirectory(Path.GetDirectoryName(notesPath)!);
        await File.WriteAllTextAsync(notesPath, """
            { "formatVersion": 1, "migrations": ["schema-cache-table-notes"], "scopes": [ { "notes": [ { "text": "Existing note" } ] } ] }
            """);
        var env = CreateEnvironment();

        var existing = Assert.Single((await env.Store.ReadAsync(_config, default)).GetNotes(NoteScope.Global));
        Assert.False(existing.IsKqlSnippet);

        await env.Manager.AddSnippetAsync(_config, NoteScope.Global, "a", "let a = 1;", default);
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(notesPath));
        Assert.Equal(1, json.RootElement.GetProperty("formatVersion").GetInt32());
        var notes = json.RootElement.GetProperty("scopes")[0].GetProperty("notes");
        Assert.False(notes[0].TryGetProperty("kind", out _));
        Assert.False(notes[0].TryGetProperty("name", out _));
        Assert.Equal("kql", notes[1].GetProperty("kind").GetString());
        Assert.Equal("a", notes[1].GetProperty("name").GetString());
    }

    [Fact]
    public async Task ImportAsync_RoundTripsSnippetsAndSkipsExistingNames()
    {
        var env = CreateEnvironment();
        await env.Manager.AddSnippetAsync(_config, NoteScope.Global, "a", "let a = 1;", default);
        var file = Path.Combine(_root, "export.json");
        await env.Manager.ExportAsync(_config, file, default);
        await env.Manager.ClearAsync(_config, null, force: true, default);
        await env.Manager.AddSnippetAsync(_config, NoteScope.Global, "b", "let b = 1;", default);

        await env.Manager.ImportAsync(_config, file, default);
        await env.Manager.UpdateAsync(_config, new NoteReference(NoteScope.Global, 2), "let a = 2;", default);
        var output = await env.Manager.ImportAsync(_config, file, default);

        Assert.Contains("Skipped 1 note", output.Message, StringComparison.Ordinal);
        var notes = (await env.Store.ReadAsync(_config, default)).GetNotes(NoteScope.Global);
        Assert.Equal(["b", "a"], notes.Select(note => note.Name));
        Assert.All(notes, note => Assert.True(note.IsKqlSnippet));
    }

    private (NotesManager Manager, FileNotesStore Store) CreateEnvironment(
        IConfirmationPrompt? prompt = null,
        IKustoService? kustoService = null,
        TextWriter? standardError = null)
    {
        var store = NotesTestSupport.CreateStore(Path.Combine(_root, "home", "notes.json"));
        var manager = new NotesManager(
            store,
            kustoService ?? new FakeKustoService((_, _, _) => throw new InvalidOperationException("Unexpected command.")),
            prompt ?? new RecordingPrompt(answer: false),
            standardError ?? TextWriter.Null,
            NullLogger<NotesManager>.Instance);
        return (manager, store);
    }

    private sealed class RecordingPrompt(bool answer) : IConfirmationPrompt
    {
        public List<string> Prompts { get; } = [];

        public Task<bool> ConfirmAsync(string prompt, CancellationToken cancellationToken)
        {
            Prompts.Add(prompt);
            return Task.FromResult(answer);
        }
    }

    private sealed class FakeKustoService(Func<ResolvedCluster, string?, string, TabularData> handler) : IKustoService
    {
        public Task<TabularData> ExecuteManagementCommandAsync(
            ResolvedCluster cluster,
            string? database,
            string command,
            IReadOnlyDictionary<string, string>? queryParameters,
            CancellationToken cancellationToken)
            => Task.FromResult(handler(cluster, database, command));

        public Task<QueryExecutionResult> ExecuteQueryAsync(
            ResolvedCluster cluster,
            string database,
            string query,
            bool includeStatistics,
            CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }
}
