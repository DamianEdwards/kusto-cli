using System.CommandLine;

namespace Kusto.Cli.Tests;

public sealed class NoteReferencesTests
{
    private const string HelpUrl = "https://help.kusto.windows.net";

    private static readonly KustoConfig Config = new()
    {
        Clusters = [new KnownCluster { Name = "help", Url = HelpUrl }],
        DefaultClusterUrl = HelpUrl,
        DefaultDatabases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [HelpUrl] = "Samples" }
    };

    [Fact]
    public void TryFormat_UsesConfiguredNameElseHost()
    {
        Assert.Equal("global#2", NoteReferences.TryFormat(Config, NoteScope.Global, 2));
        Assert.Equal("help/Samples/StormEvents#1", NoteReferences.TryFormat(Config, NoteScope.ForTable(HelpUrl, "Samples", "StormEvents"), 1));
        Assert.Equal("other.kusto.windows.net/Db#3", NoteReferences.TryFormat(Config, NoteScope.ForDatabase("https://other.kusto.windows.net", "Db"), 3));
        Assert.Null(NoteReferences.TryFormat(Config, NoteScope.ForTable(HelpUrl, "Samples", "a/b"), 1));
    }

    [Theory]
    [InlineData("global#3", null, null, null, 3)]
    [InlineData("help#1", HelpUrl, null, null, 1)]
    [InlineData("HELP/Samples#2", HelpUrl, "Samples", null, 2)]
    [InlineData("help.kusto.windows.net/Samples/StormEvents#4", HelpUrl, "Samples", "StormEvents", 4)]
    [InlineData("other.kusto.windows.net#1", "https://other.kusto.windows.net", null, null, 1)]
    public void Parse_ResolvesScopeAndId(string reference, string? clusterUrl, string? database, string? table, int id)
    {
        var parsed = NoteReferences.Parse(Config, reference);

        Assert.Equal(NoteScope.Create(clusterUrl, database, table), parsed.Scope);
        Assert.Equal(id, parsed.Id);
    }

    [Theory]
    [InlineData("global")]
    [InlineData("help#x")]
    [InlineData("help#0")]
    [InlineData("help//Samples#1")]
    [InlineData("a/b/c/d#1")]
    [InlineData("not a cluster#1")]
    public void Parse_RejectsInvalidReferences(string reference)
    {
        Assert.Throws<UserFacingException>(() => NoteReferences.Parse(Config, reference));
    }

    [Fact]
    public void ResolveReadScope_NeverAppliesDefaults()
    {
        Assert.Equal(NoteScope.Global, NotesCommands.ResolveReadScope(Config, new NotesCommands.ScopeValues(null, null, null, false)));
        Assert.Throws<UserFacingException>(() =>
            NotesCommands.ResolveReadScope(Config, new NotesCommands.ScopeValues(null, null, "StormEvents", false)));
        Assert.Equal(
            NoteScope.ForDatabase(HelpUrl, "Samples"),
            NotesCommands.ResolveReadScope(Config, new NotesCommands.ScopeValues("help", "Samples", null, false)));
    }

    [Fact]
    public void ResolveWriteScope_FillsMissingAncestorsFromDefaults()
    {
        var resolver = new KustoConnectionResolver();

        Assert.Equal(
            NoteScope.ForTable(HelpUrl, "Samples", "StormEvents"),
            NotesCommands.ResolveWriteScope(Config, resolver, new NotesCommands.ScopeValues(null, null, "StormEvents", false), "missing"));
        Assert.Equal(
            NoteScope.ForCluster(HelpUrl),
            NotesCommands.ResolveWriteScope(Config, resolver, new NotesCommands.ScopeValues("help", null, null, false), "missing"));
        Assert.Equal(
            NoteScope.Global,
            NotesCommands.ResolveWriteScope(Config, resolver, new NotesCommands.ScopeValues(null, null, null, true), "missing"));

        var missing = Assert.Throws<UserFacingException>(() =>
            NotesCommands.ResolveWriteScope(Config, resolver, new NotesCommands.ScopeValues(null, null, null, false), "missing"));
        Assert.Equal("missing", missing.Message);
        Assert.Throws<UserFacingException>(() =>
            NotesCommands.ResolveWriteScope(Config, resolver, new NotesCommands.ScopeValues("help", null, null, true), "missing"));
    }

    [Fact]
    public async Task ResolveNoteTextAsync_ReadsStdinForDash()
    {
        Assert.Equal("inline", await NotesCommands.ResolveNoteTextAsync("inline", false, TextReader.Null, default));
        Assert.Equal("line1\nline2", await NotesCommands.ResolveNoteTextAsync("-", true, new StringReader("line1\nline2"), default));
        await Assert.ThrowsAsync<UserFacingException>(() => NotesCommands.ResolveNoteTextAsync("-", false, TextReader.Null, default));
    }

    [Theory]
    [InlineData("notes", "list", "--search", "a b", "--take", "5", "--exact-scope", "--full")]
    [InlineData("note", "ls", "--db", "Samples")]
    [InlineData("notes", "show", "help/Samples#1")]
    [InlineData("notes", "show", "--cluster", "help", "--database", "Samples", "--table", "T", "--no-inherited")]
    [InlineData("notes", "add", "-", "--global")]
    [InlineData("notes", "update", "global#1", "text")]
    [InlineData("notes", "rm", "global#1")]
    [InlineData("notes", "clear", "--all", "-f")]
    [InlineData("notes", "purge", "--cluster", "help", "--force")]
    [InlineData("notes", "export", "notes.json")]
    [InlineData("notes", "import", "notes.json")]
    [InlineData("table", "notes", "StormEvents", "--add", "note")]
    [InlineData("notes")]
    [InlineData("notes", "--cluster", "help", "--database", "Samples")]
    [InlineData("notes", "add", "--kql", "--name", "a", "--description", "What a returns", "--global", "let a = 1;")]
    [InlineData("notes", "update", "global#1", "--description", "What a returns")]
    [InlineData("query", "print 1", "--timeout", "10m")]
    public void Parse_NotesCommands(params string[] args)
    {
        var result = CommandFactory.CreateRootCommand().Parse(args, new ParserConfiguration());
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_BareNotesRunsList()
    {
        var result = CommandFactory.CreateRootCommand().Parse(["notes", "--kql"], new ParserConfiguration());

        Assert.Empty(result.Errors);
        Assert.Equal("notes", result.CommandResult.Command.Name);
        Assert.NotNull(result.CommandResult.Command.Action);
    }
}
