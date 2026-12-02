using System.Text.RegularExpressions;
using Kusto.Language;

namespace Kusto.Cli;

internal static partial class QueryValidator
{
    /// <summary>
    /// 'kusto query' only sends KQL queries (the v2 query endpoint rejects control commands). Fail locally for
    /// text that starts with a control command such as <c>.show tables</c> and point at the matching command,
    /// rather than routing commands to the management endpoint, so <c>kusto query</c> can never run a command.
    /// </summary>
    public static void EnsureNotControlCommand(string query)
        => EnsureNotControlCommand(query, null, null, null);

    /// <summary>
    /// Same as <see cref="EnsureNotControlCommand(string)"/>, and when the command has a direct CLI equivalent
    /// (<c>.show tables</c>, <c>.show databases</c>, <c>.show table T [schema]</c>, optionally filtered by name),
    /// the error names the exact replacement command for the resolved cluster and database.
    /// </summary>
    public static void EnsureNotControlCommand(string query, KustoConfig? config, string? clusterUrl, string? database)
    {
        var commandText = GetLeadingControlCommand(query);
        if (commandText is null)
        {
            return;
        }

        var verb = commandText.Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries);
        var name = verb.Length >= 2 ? $"{verb[0]} {verb[1]}" : verb[0];
        var lead = $"'kusto query' runs KQL queries, not control commands like '{name}'.";
        if (config is not null && clusterUrl is not null &&
            TryBuildReplacement(GetControlCommandText(query), config, clusterUrl, database) is { } replacement)
        {
            throw new UserFacingException($"{lead} Run this instead: {replacement}");
        }

        throw new UserFacingException(
            $"{lead} " +
            "Use 'kusto database list' for databases, 'kusto table list' for tables, and 'kusto table show <table>' for a table's schema. " +
            "Other control commands aren't supported by this CLI.");
    }

    /// <summary>
    /// Maps a <c>.show</c> command to the equivalent CLI command, or returns null when there isn't an exact one.
    /// Name filters map to <c>--filter</c> anchors: contains/has as-is, startswith <c>^x</c>, endswith <c>x$</c>,
    /// and equality <c>^x$</c>; <c>take</c>/<c>limit</c> map to <c>--take</c>.
    /// </summary>
    internal static string? TryBuildReplacement(string commandText, KustoConfig config, string clusterUrl, string? database)
    {
        var segments = commandText.Split('|', StringSplitOptions.TrimEntries);
        var head = WhitespacePattern().Replace(segments[0], " ");
        var cluster = NotesManager.QuoteArgument(NoteReferences.GetClusterLabel(config, clusterUrl));
        var databaseArgument = string.IsNullOrWhiteSpace(database) ? "<database>" : NotesManager.QuoteArgument(database);

        if (ShowTablePattern().Match(head) is { Success: true } tableMatch)
        {
            return segments.Length == 1
                ? $"kusto table show {NotesManager.QuoteArgument(UnbracketName(tableMatch.Groups["name"].Value))} --cluster {cluster} --database {databaseArgument}"
                : null;
        }

        string baseCommand;
        string nameColumn;
        if (string.Equals(head, ".show tables", StringComparison.OrdinalIgnoreCase))
        {
            baseCommand = $"kusto table list --cluster {cluster} --database {databaseArgument}";
            nameColumn = "TableName";
        }
        else if (string.Equals(head, ".show databases", StringComparison.OrdinalIgnoreCase))
        {
            baseCommand = $"kusto database list --cluster {cluster}";
            nameColumn = "DatabaseName";
        }
        else
        {
            return null;
        }

        string? filter = null;
        string? take = null;
        foreach (var segment in segments.Skip(1))
        {
            if (filter is null && take is null && WhereNamePattern().Match(segment) is { Success: true } where &&
                string.Equals(where.Groups["column"].Value, nameColumn, StringComparison.OrdinalIgnoreCase))
            {
                var value = where.Groups["value"].Value;
                if (value.Length == 0 || value.Contains('^') || value.Contains('$'))
                {
                    return null;
                }

                filter = where.Groups["op"].Value.ToLowerInvariant() switch
                {
                    "startswith" or "startswith_cs" => $"^{value}",
                    "endswith" or "endswith_cs" => $"{value}$",
                    "==" or "=~" => $"^{value}$",
                    _ => value
                };
                continue;
            }

            if (take is null && TakePattern().Match(segment) is { Success: true } takeMatch)
            {
                take = takeMatch.Groups["count"].Value;
                continue;
            }

            if (ProjectNamePattern().Match(segment) is { Success: true } project &&
                string.Equals(project.Groups["column"].Value, nameColumn, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return null;
        }

        var builder = new System.Text.StringBuilder(baseCommand);
        if (filter is not null)
        {
            builder.Append(" --filter ").Append(filter.Contains('^') || filter.Contains('$')
                ? $"\"{filter.Replace("\"", "\\\"", StringComparison.Ordinal)}\""
                : NotesManager.QuoteArgument(filter));
        }

        if (take is not null)
        {
            builder.Append(" --take ").Append(take);
        }

        return builder.ToString();
    }

    private static string UnbracketName(string name)
    {
        if (name.Length > 4 && name.StartsWith("['", StringComparison.Ordinal) && name.EndsWith("']", StringComparison.Ordinal))
        {
            return name[2..^2];
        }

        if (name.Length > 4 && name.StartsWith("[\"", StringComparison.Ordinal) && name.EndsWith("\"]", StringComparison.Ordinal))
        {
            return name[2..^2];
        }

        return name;
    }

    /// <summary>The control command from its first line to the end, without comment lines.</summary>
    private static string GetControlCommandText(string query)
    {
        var lines = query.ReplaceLineEndings("\n").Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.Length > 0 && !line.StartsWith("//", StringComparison.Ordinal));
        return string.Join(' ', lines);
    }

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespacePattern();

    [GeneratedRegex(@"^\.show table (?<name>[A-Za-z_][A-Za-z0-9_]*|\['[^']+'\]|\[""[^""]+""\])(?: (?:schema|cslschema|schema as json))?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ShowTablePattern();

    [GeneratedRegex(@"^where\s+(?<column>\w+)\s+(?<op>contains_cs|contains|has_cs|has|startswith_cs|startswith|endswith_cs|endswith|==|=~)\s*(?:""(?<value>[^""\\]*)""|'(?<value>[^'\\]*)')$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WhereNamePattern();

    [GeneratedRegex(@"^(?:take|limit)\s+(?<count>[1-9][0-9]{0,8})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TakePattern();

    [GeneratedRegex(@"^project\s+(?<column>\w+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ProjectNamePattern();

    internal static string? GetLeadingControlCommand(string query)
    {
        foreach (var rawLine in query.ReplaceLineEndings("\n").Split('\n'))
        {
            var line = rawLine.TrimStart();
            if (line.Length == 0 || line.StartsWith("//", StringComparison.Ordinal))
            {
                continue;
            }

            return line.StartsWith('.') ? line : null;
        }

        return null;
    }
    public static void Validate(string query, string errorPrefix = "The query is invalid", string? errorSuffix = null)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            throw new UserFacingException("The query text cannot be empty.");
        }

        var parsedQuery = KustoCode.Parse(query);
        var errors = parsedQuery.GetDiagnostics()
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ToArray();

        if (errors.Length == 0)
        {
            return;
        }

        var primaryError = errors[0];
        var additionalErrorsSuffix = errors.Length > 1
            ? $" (and {errors.Length - 1} more error(s))"
            : string.Empty;
        var locationSuffix = primaryError.HasLocation
            ? FormatLocation(query, primaryError.Start)
            : string.Empty;

        throw new UserFacingException($"{errorPrefix}{locationSuffix}: {primaryError.Message}{additionalErrorsSuffix}{errorSuffix}");
    }

    private static string FormatLocation(string query, int start)
    {
        var line = 1;
        var column = 1;

        for (var i = 0; i < start && i < query.Length; i++)
        {
            if (query[i] == '\r')
            {
                if (i + 1 < query.Length && query[i + 1] == '\n')
                {
                    i++;
                }

                line++;
                column = 1;
                continue;
            }

            if (query[i] == '\n')
            {
                line++;
                column = 1;
                continue;
            }

            column++;
        }

        return $" at line {line}, column {column}";
    }
}
