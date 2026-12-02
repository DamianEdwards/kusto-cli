using Microsoft.Extensions.Logging.Abstractions;

namespace Kusto.Cli.Tests;

public sealed class NoteHintsTests : IDisposable
{
    private const string HelpUrl = "https://help.kusto.windows.net";
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-12-01T00:00:00Z");

    private readonly string _root = NotesTestSupport.CreateTemporaryDirectory();
    private readonly KustoConfig _config = new() { Clusters = [new KnownCluster { Name = "help", Url = HelpUrl }] };
    private readonly NotesDocument _document = new();

    public void Dispose() => NotesTestSupport.DeleteDirectory(_root);

    [Fact]
    public void FindReferencedNotedTables_MatchesWholeIdentifiersCaseInsensitively()
    {
        AddNote(NoteScope.ForTable(HelpUrl, "Samples", "StormEvents"));
        AddNote(NoteScope.ForTable(HelpUrl, "Samples", "Storm"));
        AddNote(NoteScope.ForTable(HelpUrl, "Samples", "PopulationData"));
        AddNote(NoteScope.ForTable(HelpUrl, "Samples", "My-Table"));
        AddNote(NoteScope.ForTable(HelpUrl, "Other", "Unrelated"));

        var tables = NoteHints.FindReferencedNotedTables(
            _document,
            HelpUrl,
            "samples",
            "stormevents | join kind=inner (['My-Table']) on State | where StormType != 'Unrelated' | extend x = PopulationData2");

        Assert.Equal(["My-Table", "StormEvents"], tables);
    }

    [Fact]
    public void QueryHints_HumanWordingListsScopesAndCommand()
    {
        AddNote(NoteScope.ForDatabase(HelpUrl, "Samples"), count: 2);
        AddNote(NoteScope.ForTable(HelpUrl, "Samples", "StormEvents"));
        AddNote(NoteScope.ForTable(HelpUrl, "Samples", "PopulationData"));

        var hints = AddQueryHints(agent: false, "StormEvents | take 5");

        var hint = Assert.Single(hints.Hints);
        Assert.Equal(HintIds.NotesAvailable, hint.Id);
        Assert.Equal(
            "3 saved notes apply to help/Samples (2 database, 1 table StormEvents). Read them: kusto notes show --cluster help --database Samples --table StormEvents",
            hint.Text);
        Assert.DoesNotContain("AI agents", hint.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void QueryHints_AgentWordingIsAddressedToAgents()
    {
        AddNote(NoteScope.ForDatabase(HelpUrl, "Samples"));

        var hint = Assert.Single(AddQueryHints(agent: true, "StormEvents | take 5").Hints);

        Assert.StartsWith("1 saved note applies to help/Samples (1 database). AI agents: read them before writing queries: kusto notes show --cluster help --database Samples", hint.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void QueryHints_MultipleTablesGetOneCommandEach()
    {
        AddNote(NoteScope.ForTable(HelpUrl, "Samples", "StormEvents"));
        AddNote(NoteScope.ForTable(HelpUrl, "Samples", "PopulationData"));

        var hint = Assert.Single(AddQueryHints(agent: false, "StormEvents | join PopulationData on State").Hints);

        Assert.Contains("(2 table: PopulationData, StormEvents)", hint.Text, StringComparison.Ordinal);
        Assert.EndsWith(
            "kusto notes show --cluster help --database Samples --table PopulationData and kusto notes show --cluster help --database Samples --table StormEvents",
            hint.Text,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, "No saved notes for help/Samples. Save useful facts for next time: kusto notes add --cluster help --database Samples \"...\". Write notes as instructions for the next session; use --table only for facts about one table. Don't save one-off results or temporary time windows; fix a note with 'kusto notes update <ref>'. Save reusable 'let' statements with --kql --name <name> for 'kusto query --use <name>'.")]
    [InlineData(true, "No saved notes for help/Samples. AI agents: if the user gave you durable facts (which tables to use, key columns, filters, gotchas) or reusable KQL, ask the user whether to save them for future sessions: kusto notes add --cluster help --database Samples \"...\". Write notes as instructions for the next session; use --table only for facts about one table. Don't save one-off results or temporary time windows; fix a note with 'kusto notes update <ref>'. Save reusable 'let' statements with --kql --name <name> for 'kusto query --use <name>'.")]
    public void QueryHints_SuggestSavingWhenDatabaseHasNoNotes(bool agent, string expected)
    {
        AddNote(NoteScope.ForDatabase(HelpUrl, "Other"));

        var hint = Assert.Single(AddQueryHints(agent, "StormEvents | take 5").Hints);

        Assert.Equal(HintIds.SaveNotes, hint.Id);
        Assert.Equal(expected, hint.Text);
    }

    [Theory]
    [InlineData("print x = 1", false)]
    [InlineData("range x from 1 to 3 step 1 | extend y = x * 2", false)]
    [InlineData("let a = 1; print a", false)]
    [InlineData("StormEvents | take 5", true)]
    [InlineData("let s = StormEvents | where State == 'TEXAS'; s | count", true)]
    public void ReferencesExternalData_IsFalseForSelfContainedQueries(string query, bool expected)
    {
        Assert.Equal(expected, NoteHints.ReferencesExternalData(query));
    }

    [Fact]
    public void DatabaseHints_SkipScopesRecentlySeen()
    {
        var databaseScope = NoteScope.ForDatabase(HelpUrl, "Samples");
        var tableScope = NoteScope.ForTable(HelpUrl, "Samples", "StormEvents");
        AddNote(databaseScope);
        AddNote(tableScope);

        var hints = new HintCollector(null);
        NoteHints.AddDatabaseHints(hints, _config, _document, HelpUrl, "Samples", ["StormEvents"], [], suggestSaving: true, scope => scope == databaseScope || scope == tableScope);
        Assert.Empty(hints.Hints);

        NoteHints.AddDatabaseHints(hints, _config, _document, HelpUrl, "Samples", ["StormEvents"], [], suggestSaving: true, scope => scope == databaseScope);
        var hint = Assert.Single(hints.Hints);
        Assert.StartsWith("1 saved note applies to help/Samples (1 table StormEvents).", hint.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NotesSeenAreRecordedAndExpireWithTheNotesAvailableWindow()
    {
        var clock = new MutableTimeProvider(Start);
        var emitter = new HintEmitter(new HintStateStore(Path.Combine(_root, "hint-state.json"), NullLogger.Instance), clock, _ => null, NullLogger.Instance);
        var configStore = new FileConfigStore(Path.Combine(_root, "config.json"));
        var databaseScope = NoteScope.ForDatabase(HelpUrl, "Samples");
        var read = new HintCollector(null);
        read.RecordNotesSeen([databaseScope]);

        await EmitAsync(emitter, configStore, read);

        Assert.True(emitter.GetRecentlySeenNotesFilter()(databaseScope));
        Assert.False(emitter.GetRecentlySeenNotesFilter()(NoteScope.ForDatabase(HelpUrl, "Other")));
        clock.Now = Start + HintIds.NotesAvailableThrottle;
        Assert.False(emitter.GetRecentlySeenNotesFilter()(databaseScope));
    }

    [Fact]
    public void QueryHints_GlobalNotesStillSuggestSavingDatabaseNotes()
    {
        AddNote(NoteScope.Global);

        var hints = AddQueryHints(agent: false, "StormEvents").Hints;

        Assert.Equal([HintIds.NotesAvailable, HintIds.SaveNotes], hints.Select(hint => hint.Id));
        Assert.Contains("(1 global)", hints[0].Text, StringComparison.Ordinal);
    }

    [Fact]
    public void QueryHints_UnreferencedTableNotesSuppressSaveHintWithoutNotesAvailable()
    {
        AddNote(NoteScope.ForTable(HelpUrl, "Samples", "PopulationData"));

        Assert.Empty(AddQueryHints(agent: false, "StormEvents | take 5").Hints);
    }

    [Fact]
    public void DatabaseHints_SkipScopesAlreadySurfaced()
    {
        var databaseScope = NoteScope.ForDatabase(HelpUrl, "Samples");
        AddNote(NoteScope.Global);
        AddNote(databaseScope);

        var hints = new HintCollector(null);
        NoteHints.AddDatabaseHints(hints, _config, _document, HelpUrl, "Samples", null, NotesManager.GetScopeChain(databaseScope), suggestSaving: false);
        Assert.Empty(hints.Hints);

        AddNote(NoteScope.ForTable(HelpUrl, "Samples", "StormEvents"), count: 2);
        NoteHints.AddDatabaseHints(hints, _config, _document, HelpUrl, "Samples", null, NotesManager.GetScopeChain(databaseScope), suggestSaving: false);
        var hint = Assert.Single(hints.Hints);
        Assert.StartsWith("2 saved notes apply to help/Samples (2 table StormEvents).", hint.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void ScopeKeysDependOnDatabaseAndReferencedTables()
    {
        AddNote(NoteScope.Global);
        AddNote(NoteScope.ForTable(HelpUrl, "Samples", "StormEvents"));

        var plain = Assert.Single(AddQueryHints(false, "print 1").Hints, hint => hint.Id == HintIds.NotesAvailable);
        var withTable = Assert.Single(AddQueryHints(false, "StormEvents").Hints);
        var otherDatabase = Assert.Single(AddQueryHints(false, "print 1", database: "Other").Hints, hint => hint.Id == HintIds.NotesAvailable);

        Assert.Equal("https://help.kusto.windows.net|samples", plain.ScopeKey);
        Assert.Equal("https://help.kusto.windows.net|samples|stormevents", withTable.ScopeKey);
        Assert.Equal("https://help.kusto.windows.net|other", otherDatabase.ScopeKey);
    }

    [Fact]
    public async Task QueryHints_AreThrottledPerScope()
    {
        AddNote(NoteScope.ForDatabase(HelpUrl, "Samples"));
        var clock = new MutableTimeProvider(Start);
        var emitter = new HintEmitter(new HintStateStore(Path.Combine(_root, "hint-state.json"), NullLogger.Instance), clock, _ => null, NullLogger.Instance);
        var configStore = new FileConfigStore(Path.Combine(_root, "config.json"));
        await configStore.SaveAsync(_config, CancellationToken.None);

        Assert.Single(await EmitAsync(emitter, configStore, AddQueryHints(false, "print 1")));
        clock.Now = Start.AddHours(3);
        Assert.Empty(await EmitAsync(emitter, configStore, AddQueryHints(false, "print 1")));
        Assert.Single(await EmitAsync(emitter, configStore, AddQueryHints(false, "print 1", database: "Other")));
        clock.Now = Start.AddHours(4);
        Assert.Single(await EmitAsync(emitter, configStore, AddQueryHints(false, "print 1")));
    }

    [Fact]
    public void ContextHint_OnlyForAgentsAndNotForContextOrNotesCommands()
    {
        var human = new HintCollector(null);
        NoteHints.AddContextHintIfApplicable(human);
        Assert.Empty(human.Hints);

        var notes = new HintCollector(new DetectedAgent("copilot"));
        notes.SuppressContextHint();
        NoteHints.AddContextHintIfApplicable(notes);
        Assert.Empty(notes.Hints);

        var context = new HintCollector(new DetectedAgent("copilot"));
        context.RecordContextRun();
        NoteHints.AddContextHintIfApplicable(context);
        Assert.Empty(context.Hints);

        var agent = new HintCollector(new DetectedAgent("copilot"));
        NoteHints.AddContextHintIfApplicable(agent);
        var hint = Assert.Single(agent.Hints);
        Assert.Equal(HintIds.Context, hint.Id);
        Assert.Null(hint.ScopeKey);
        Assert.Equal("AI agents: run 'kusto context' to see configured clusters, databases, and saved notes.", hint.Text);
        Assert.False(hint.ShouldShow!(new HintState { LastContextRunUtc = Start }, Start.AddHours(11)));
        Assert.True(hint.ShouldShow!(new HintState { LastContextRunUtc = Start }, Start.AddHours(12)));
        Assert.True(hint.ShouldShow!(new HintState(), Start));
    }

    private HintCollector AddQueryHints(bool agent, string query, string database = "Samples")
    {
        var hints = new HintCollector(agent ? new DetectedAgent("copilot") : null);
        var tables = NoteHints.FindReferencedNotedTables(_document, HelpUrl, database, query);
        NoteHints.AddDatabaseHints(hints, _config, _document, HelpUrl, database, tables, [], suggestSaving: true);
        return hints;
    }

    private void AddNote(NoteScope scope, int count = 1)
    {
        for (var i = 0; i < count; i++)
        {
            _document.AddNoteIfMissing(scope, new NoteEntry { Text = $"{scope} note {i}" });
        }
    }

    private static async Task<List<string>> EmitAsync(HintEmitter emitter, IConfigStore configStore, HintCollector hints)
    {
        using var stderr = new StringWriter();
        await emitter.EmitAsync(hints, configStore, stderr, false, CancellationToken.None);
        return stderr.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).ToList();
    }

    private sealed class MutableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
