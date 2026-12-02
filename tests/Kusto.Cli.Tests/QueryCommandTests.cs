using System.CommandLine;

namespace Kusto.Cli.Tests;

[Collection("Console")]
public sealed class QueryCommandTests
{
    [Fact]
    public async Task Query_WithJsonFormatAndChart_ReturnsError()
    {
        var rootCommand = CommandFactory.CreateRootCommand();

        var exitCode = await rootCommand.Parse(["--format", "json", "query", "print 1", "--chart"], new ParserConfiguration())
            .InvokeAsync();

        Assert.Equal(1, exitCode);
    }

    [Fact]
    public async Task Query_WithCsvFormatAndChart_ReturnsError()
    {
        var rootCommand = CommandFactory.CreateRootCommand();
        var originalError = Console.Error;
        using var errorWriter = new StringWriter();
        Console.SetError(errorWriter);

        try
        {
            var exitCode = await rootCommand.Parse(["--format", "csv", "query", "print 1", "--chart"], new ParserConfiguration())
                .InvokeAsync();

            Assert.Equal(1, exitCode);
            Assert.Contains("--chart can't be used with --format csv.", errorWriter.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Console.SetError(originalError);
        }
    }

    [Fact]
    public async Task Query_WithCsvFormatAndShowStats_ReturnsError()
    {
        var rootCommand = CommandFactory.CreateRootCommand();
        var originalError = Console.Error;
        using var errorWriter = new StringWriter();
        Console.SetError(errorWriter);

        try
        {
            var exitCode = await rootCommand.Parse(["--format", "csv", "query", "print 1", "--show-stats"], new ParserConfiguration())
                .InvokeAsync();

            Assert.Equal(1, exitCode);
            Assert.Contains("--show-stats can't be used with --format csv.", errorWriter.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Console.SetError(originalError);
        }
    }

    [Fact]
    public async Task ClusterList_WithCsvFormat_ReturnsError()
    {
        var rootCommand = CommandFactory.CreateRootCommand();
        var originalError = Console.Error;
        using var errorWriter = new StringWriter();
        Console.SetError(errorWriter);

        try
        {
            var exitCode = await rootCommand.Parse(["cluster", "list", "--format", "csv"], new ParserConfiguration())
                .InvokeAsync();

            Assert.Equal(1, exitCode);
            Assert.Contains("'csv' is not supported for this command.", errorWriter.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Console.SetError(originalError);
        }
    }

    [Fact]
    public async Task Query_WithInvalidSyntax_ReturnsValidationError()
    {
        var rootCommand = CommandFactory.CreateRootCommand();
        var originalError = Console.Error;
        using var errorWriter = new StringWriter();
        Console.SetError(errorWriter);

        try
        {
            var exitCode = await rootCommand.Parse(
                    ["query", "StormEvents | where", "--cluster", "https://help.kusto.windows.net", "--database", "Samples"],
                    new ParserConfiguration())
                .InvokeAsync();

            Assert.Equal(1, exitCode);
            Assert.Contains("The query is invalid", errorWriter.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Console.SetError(originalError);
        }
    }

    [Fact]
    public async Task Query_WithUnknownSnippet_FailsLocallyBeforeSending()
    {
        var root = Path.Combine(Path.GetTempPath(), $"kusto-query-use-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var variables = new Dictionary<string, string?>
        {
            ["KUSTO_HOME"] = root,
            ["KUSTO_CONFIG_PATH"] = Path.Combine(root, "config.json"),
            ["KUSTO_NOTES_PATH"] = Path.Combine(root, "notes.json"),
            ["KUSTO_SCHEMA_CACHE_PATH"] = Path.Combine(root, "cache"),
            ["KUSTO_HINTS"] = "off"
        };
        var original = variables.Keys.ToDictionary(key => key, Environment.GetEnvironmentVariable);
        var originalError = Console.Error;
        using var errorWriter = new StringWriter();
        Console.SetError(errorWriter);

        try
        {
            foreach (var (key, value) in variables)
            {
                Environment.SetEnvironmentVariable(key, value);
            }

            // Port 9 discards traffic, so a request that was sent would fail with a different error.
            var exitCode = await CommandFactory.CreateRootCommand().Parse(
                    ["query", "--use", "missingSnippet", "missingSnippet | take 1", "--cluster", "https://localhost:9", "--database", "Samples"],
                    new ParserConfiguration())
                .InvokeAsync();

            Assert.Equal(1, exitCode);
            Assert.Contains("No KQL snippet named 'missingSnippet' saved for localhost/Samples", errorWriter.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Console.SetError(originalError);
            foreach (var (key, value) in original)
            {
                Environment.SetEnvironmentVariable(key, value);
            }

            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Query_WithShowTablesAndNoDatabase_NamesReplacementCommandLocally()
    {
        var root = Path.Combine(Path.GetTempPath(), $"kusto-query-show-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var variables = new Dictionary<string, string?>
        {
            ["KUSTO_HOME"] = root,
            ["KUSTO_CONFIG_PATH"] = Path.Combine(root, "config.json"),
            ["KUSTO_NOTES_PATH"] = Path.Combine(root, "notes.json"),
            ["KUSTO_SCHEMA_CACHE_PATH"] = Path.Combine(root, "cache"),
            ["KUSTO_HINTS"] = "off"
        };
        var original = variables.Keys.ToDictionary(key => key, Environment.GetEnvironmentVariable);
        var originalError = Console.Error;
        using var errorWriter = new StringWriter();
        Console.SetError(errorWriter);

        try
        {
            foreach (var (key, value) in variables)
            {
                Environment.SetEnvironmentVariable(key, value);
            }

            var exitCode = await CommandFactory.CreateRootCommand().Parse(
                    ["query", ".show tables | where TableName startswith 'Storm'", "--cluster", "https://localhost:9"],
                    new ParserConfiguration())
                .InvokeAsync();

            Assert.Equal(1, exitCode);
            Assert.Contains(
                "Run this instead: kusto table list --cluster localhost --database <database> --filter \"^Storm\"",
                errorWriter.ToString(),
                StringComparison.Ordinal);
        }
        finally
        {
            Console.SetError(originalError);
            foreach (var (key, value) in original)
            {
                Environment.SetEnvironmentVariable(key, value);
            }

            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Query_WithOutputChartWidth_WithoutOutputChart_ReturnsError()
    {
        var rootCommand = CommandFactory.CreateRootCommand();
        var originalError = Console.Error;
        using var errorWriter = new StringWriter();
        Console.SetError(errorWriter);

        try
        {
            var exitCode = await rootCommand.Parse(
                    ["query", "print 1", "--output-chart-width", "1024"],
                    new ParserConfiguration())
                .InvokeAsync();

            Assert.Equal(1, exitCode);
            Assert.Contains("--output-chart", errorWriter.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Console.SetError(originalError);
        }
    }

    [Fact]
    public async Task Query_WithOutputChartHeight_WithoutOutputChart_ReturnsError()
    {
        var rootCommand = CommandFactory.CreateRootCommand();
        var originalError = Console.Error;
        using var errorWriter = new StringWriter();
        Console.SetError(errorWriter);

        try
        {
            var exitCode = await rootCommand.Parse(
                    ["query", "print 1", "--output-chart-height", "600"],
                    new ParserConfiguration())
                .InvokeAsync();

            Assert.Equal(1, exitCode);
            Assert.Contains("--output-chart", errorWriter.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Console.SetError(originalError);
        }
    }
}

[CollectionDefinition("Console", DisableParallelization = true)]
public sealed class ConsoleCollectionDefinition;

