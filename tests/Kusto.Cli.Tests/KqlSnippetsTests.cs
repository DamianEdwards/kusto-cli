namespace Kusto.Cli.Tests;

public sealed class KqlSnippetsTests
{
    private const string HelpUrl = "https://help.kusto.windows.net";

    private readonly KustoConfig _config = new()
    {
        Clusters = [new KnownCluster { Name = "help", Url = HelpUrl }]
    };

    [Theory]
    [InlineData("aspireCliEvents")]
    [InlineData("_private1")]
    public void ValidateName_AcceptsPlainIdentifiers(string name)
    {
        Assert.Equal(name, KqlSnippets.ValidateName($" {name} "));
    }

    [Theory]
    [InlineData("1events")]
    [InlineData("my-snippet")]
    [InlineData("two words")]
    [InlineData("where")]
    public void ValidateName_RejectsInvalidIdentifiersAndKeywords(string name)
    {
        var exception = Assert.Throws<UserFacingException>(() => KqlSnippets.ValidateName(name));
        Assert.Contains("isn't a valid snippet name", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateText_AcceptsLetStatements()
    {
        KqlSnippets.ValidateText("// States\nlet stormStates = StormEvents | distinct State;\nlet f = (x:string) { x };");
    }

    [Theory]
    [InlineData("let stormStates = StormEvents | distinct State")]
    [InlineData("StormEvents | where")]
    public void ValidateText_RejectsTextAQueryCannotFollow(string text)
    {
        var exception = Assert.Throws<UserFacingException>(() => KqlSnippets.ValidateText(text));
        Assert.StartsWith("The KQL snippet is invalid", exception.Message, StringComparison.Ordinal);
        Assert.Contains("ending with ';'", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ParseNames_SplitsCommasAndRepeatsAndRemovesDuplicates()
    {
        var names = KqlSnippets.ParseNames(["a, b", "A", "c"]);

        Assert.Equal(["a", "b", "c"], names);
    }

    [Fact]
    public void Resolve_NearestScopeWins()
    {
        var document = new NotesDocument();
        AddSnippet(document, NoteScope.Global, "events", "let events = 1;");
        AddSnippet(document, NoteScope.ForCluster(HelpUrl), "events", "let events = 2;");
        AddSnippet(document, NoteScope.ForDatabase(HelpUrl, "Samples"), "events", "let events = 3;");
        AddSnippet(document, NoteScope.ForDatabase(HelpUrl, "Other"), "events", "let events = 4;");
        AddSnippet(document, NoteScope.Global, "globalOnly", "let globalOnly = 5;");

        var snippets = KqlSnippets.Resolve(_config, document, HelpUrl, "samples", ["events", "GLOBALONLY"], "events | take 1");

        Assert.Equal(["let events = 3;", "let globalOnly = 5;"], snippets.Select(snippet => snippet.Note.Text));
        Assert.Equal(NoteScope.ForDatabase(HelpUrl, "Samples"), snippets[0].Scope);
    }

    [Fact]
    public void Resolve_SingleTableSnippetWinsOverDatabase()
    {
        var document = new NotesDocument();
        AddSnippet(document, NoteScope.ForDatabase(HelpUrl, "Samples"), "events", "let events = 1;");
        AddSnippet(document, NoteScope.ForTable(HelpUrl, "Samples", "StormEvents"), "events", "let events = 2;");

        var snippet = Assert.Single(KqlSnippets.Resolve(_config, document, HelpUrl, "Samples", ["events"], "events"));

        Assert.Equal("let events = 2;", snippet.Note.Text);
    }

    [Fact]
    public void Resolve_SeveralTableSnippets_PrefersTheTableInTheQuery()
    {
        var document = new NotesDocument();
        AddSnippet(document, NoteScope.ForTable(HelpUrl, "Samples", "StormEvents"), "events", "let events = 1;");
        AddSnippet(document, NoteScope.ForTable(HelpUrl, "Samples", "PopulationData"), "events", "let events = 2;");

        var snippet = Assert.Single(KqlSnippets.Resolve(_config, document, HelpUrl, "Samples", ["events"], "PopulationData | join events on State"));
        Assert.Equal("let events = 2;", snippet.Note.Text);

        var exception = Assert.Throws<UserFacingException>(() => KqlSnippets.Resolve(_config, document, HelpUrl, "Samples", ["events"], "events"));
        Assert.Contains("saved for several tables in help/Samples (PopulationData, StormEvents)", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Resolve_UnknownNames_FailWithEveryMissingName()
    {
        var document = new NotesDocument();
        AddSnippet(document, NoteScope.ForDatabase(HelpUrl, "Other"), "events", "let events = 1;");
        document.GetOrAddScope(NoteScope.ForDatabase(HelpUrl, "Samples")).Notes.Add(new NoteEntry { Text = "plain text note named nothing" });

        var exception = Assert.Throws<UserFacingException>(() => KqlSnippets.Resolve(_config, document, HelpUrl, "Samples", ["events", "other"], "events"));

        Assert.StartsWith("No KQL snippets named 'events', 'other' saved for help/Samples", exception.Message, StringComparison.Ordinal);
        Assert.Contains("kusto notes list --kql --cluster help --database Samples", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Combine_PrependsSnippetsInRequestedOrder()
    {
        var first = new KqlSnippets.ResolvedSnippet("a", NoteScope.Global, new NoteEntry { Text = "let a = 1;\n" });
        var second = new KqlSnippets.ResolvedSnippet("b", NoteScope.Global, new NoteEntry { Text = "let b = a + 1;" });

        var combined = KqlSnippets.Combine([first, second], "print b");

        Assert.Equal("let a = 1;\nlet b = a + 1;\nprint b", combined);
        QueryValidator.Validate(combined);
    }

    private static void AddSnippet(NotesDocument document, NoteScope scope, string name, string text)
        => document.GetOrAddScope(scope).Notes.Add(new NoteEntry { Name = name, Kind = NoteKinds.Kql, Text = text });
}
