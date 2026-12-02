namespace Kusto.Cli.Tests;

public sealed class QueryValidatorTests
{
    [Theory]
    [InlineData("print 1")]
    [InlineData("StormEvents | take 5")]
    public void Validate_ValidQuery_DoesNotThrow(string query)
    {
        QueryValidator.Validate(query);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void Validate_EmptyQuery_ThrowsUserFacingException(string query)
    {
        var exception = Assert.Throws<UserFacingException>(() => QueryValidator.Validate(query));
        Assert.Contains("cannot be empty", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("StormEvents | where")]
    [InlineData("print(")]
    public void Validate_InvalidQuery_ThrowsUserFacingException(string query)
    {
        var exception = Assert.Throws<UserFacingException>(() => QueryValidator.Validate(query));
        Assert.Contains("The query is invalid", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_MultilineInvalidQuery_IncludesLineAndColumn()
    {
        var exception = Assert.Throws<UserFacingException>(() => QueryValidator.Validate("print 1\r\n| where"));
        Assert.Contains("at line 2, column 8", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(".show tables")]
    [InlineData("  .show table StormEvents extents")]
    [InlineData("// list tables\n\n.show tables | project TableName")]
    public void EnsureNotControlCommand_RejectsControlCommandsLocally(string query)
    {
        var exception = Assert.Throws<UserFacingException>(() => QueryValidator.EnsureNotControlCommand(query));
        Assert.Contains("'.show table", exception.Message, StringComparison.Ordinal);
        Assert.Contains("kusto table list", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("print '.show tables'")]
    [InlineData("// .show tables\nStormEvents | take 1")]
    public void EnsureNotControlCommand_AllowsQueries(string query)
    {
        QueryValidator.EnsureNotControlCommand(query);
    }

    [Theory]
    [InlineData(".show tables", "kusto table list --cluster help --database Samples")]
    [InlineData(".show tables | where TableName contains \"storm\"", "kusto table list --cluster help --database Samples --filter storm")]
    [InlineData(".show  tables\n| where TableName has 'storm'\n| project TableName", "kusto table list --cluster help --database Samples --filter storm")]
    [InlineData(".show tables | where TableName startswith \"Storm\" | take 5", "kusto table list --cluster help --database Samples --filter \"^Storm\" --take 5")]
    [InlineData(".show tables | where TableName endswith \"Events\"", "kusto table list --cluster help --database Samples --filter \"Events$\"")]
    [InlineData(".show tables | where TableName == \"StormEvents\"", "kusto table list --cluster help --database Samples --filter \"^StormEvents$\"")]
    [InlineData(".show databases | where DatabaseName contains \"Sam\"", "kusto database list --cluster help --filter Sam")]
    [InlineData(".show table StormEvents schema", "kusto table show StormEvents --cluster help --database Samples")]
    [InlineData(".show table ['Storm Events']", "kusto table show \"Storm Events\" --cluster help --database Samples")]
    public void EnsureNotControlCommand_NamesExactReplacement(string query, string expected)
    {
        var config = new KustoConfig();
        config.Clusters.Add(new KnownCluster { Name = "help", Url = "https://help.kusto.windows.net" });

        var exception = Assert.Throws<UserFacingException>(() =>
            QueryValidator.EnsureNotControlCommand(query, config, "https://help.kusto.windows.net", "Samples"));

        Assert.EndsWith($"Run this instead: {expected}", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EnsureNotControlCommand_WithoutDatabase_UsesPlaceholder()
    {
        var exception = Assert.Throws<UserFacingException>(() =>
            QueryValidator.EnsureNotControlCommand(".show tables", new KustoConfig(), "https://help.kusto.windows.net", null));

        Assert.EndsWith("kusto table list --cluster help.kusto.windows.net --database <database>", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(".show tables | where TableName matches regex \"^S\"")]
    [InlineData(".show tables | where Folder == \"x\"")]
    [InlineData(".show table StormEvents extents")]
    [InlineData(".show functions")]
    public void EnsureNotControlCommand_WithoutExactEquivalent_FallsBackToPointers(string query)
    {
        var exception = Assert.Throws<UserFacingException>(() =>
            QueryValidator.EnsureNotControlCommand(query, new KustoConfig(), "https://help.kusto.windows.net", "Samples"));

        Assert.DoesNotContain("Run this instead", exception.Message, StringComparison.Ordinal);
        Assert.Contains("kusto table list", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, null, true)]
    [InlineData(true, null, false)]
    [InlineData(false, "off", false)]
    [InlineData(false, "on", true)]
    [InlineData(true, "on", false)]
    public void ExplorerUrlSettings_IsEnabled_HonorsOptionAndEnvironment(bool noExplorerUrl, string? environmentValue, bool expected)
    {
        Assert.Equal(expected, ExplorerUrlSettings.IsEnabled(noExplorerUrl, environmentValue));
    }

    [Theory]
    [InlineData("300", 300)]
    [InlineData("90s", 90)]
    [InlineData("10m", 600)]
    [InlineData("1h", 3600)]
    [InlineData("45m30s", 2730)]
    [InlineData("00:05:00", 300)]
    public void KustoTimeouts_Parse_AcceptsDurations(string value, int expectedSeconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), KustoTimeouts.Parse(value));
    }

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("2h")]
    [InlineData("soon")]
    public void KustoTimeouts_Parse_RejectsInvalidDurations(string value)
    {
        var exception = Assert.Throws<UserFacingException>(() => KustoTimeouts.Parse(value));
        Assert.Contains("--timeout", exception.Message, StringComparison.Ordinal);
    }
}
