using System.CommandLine;
using System.Globalization;

namespace Kusto.Cli;

/// <summary>
/// Builds the top-level <c>kusto context</c> command.
/// </summary>
internal static class ContextCommands
{
    public static Command Create(Option<string> formatOption, Option<string?> logLevelOption)
    {
        var clusterOption = new Option<string?>("--cluster")
        {
            Description = "Focus on this cluster (saved name, URL, or host): list it first and include its notes in full. Other clusters are still listed. Defaults are never applied as focus."
        };
        var databaseOption = new Option<string?>("--database")
        {
            Description = "Focus on this database: list it first and include its notes in full. Without --cluster, matches the database on any cluster."
        };
        databaseOption.Aliases.Add("--db");
        var maxCharsOption = new Option<int>("--max-chars")
        {
            Description = $"Maximum characters of rendered output for the chosen --format (minimum {ContextManager.MinMaxChars.ToString(CultureInfo.InvariantCulture)}).",
            DefaultValueFactory = _ => ContextManager.DefaultMaxChars
        };

        var command = new Command(
            "context",
            "Start here. One fast, offline, bounded overview: default cluster/database, saved clusters, known databases, and saved notes (global notes in full). Makes no network calls. Use --cluster/--database to focus and --format json for structured output.")
        {
            clusterOption,
            databaseOption,
            maxCharsOption
        };
        command.SetAction((parseResult, cancellationToken) =>
        {
            var cluster = parseResult.GetValue(clusterOption);
            var database = parseResult.GetValue(databaseOption);
            var maxChars = parseResult.GetValue(maxCharsOption);
            var formatToken = parseResult.GetRequiredValue(formatOption);
            return CliRunner.RunAsync(formatToken, parseResult.GetValue(logLevelOption), (runtime, ct) =>
                ExecuteAsync(runtime, cluster, database, maxChars, CliRunner.ParseOutputFormatToken(formatToken), ct),
                cancellationToken);
        });
        return command;
    }

    internal static async Task<CliOutput> ExecuteAsync(
        CliRuntime runtime,
        string? cluster,
        string? database,
        int maxChars,
        OutputFormat format,
        CancellationToken cancellationToken)
    {
        runtime.Hints.RecordContextRun();
        var config = await runtime.ConfigStore.LoadAsync(cancellationToken);
        var clusterUrl = string.IsNullOrWhiteSpace(cluster) ? null : NoteReferences.ResolveClusterReference(config, cluster);
        var options = new ContextOptions(clusterUrl, string.IsNullOrWhiteSpace(database) ? null : database.Trim(), maxChars);
        return await runtime.ContextManager.BuildAsync(config, options, format, cancellationToken);
    }
}
