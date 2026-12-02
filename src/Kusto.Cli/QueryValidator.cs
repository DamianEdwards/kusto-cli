using Kusto.Language;

namespace Kusto.Cli;

internal static class QueryValidator
{
    /// <summary>
    /// 'kusto query' only sends KQL queries (the v2 query endpoint rejects control commands). Fail locally for
    /// text that starts with a control command such as <c>.show tables</c> and point at the matching command,
    /// rather than routing commands to the management endpoint, so <c>kusto query</c> can never run a command.
    /// </summary>
    public static void EnsureNotControlCommand(string query)
    {
        var commandText = GetLeadingControlCommand(query);
        if (commandText is null)
        {
            return;
        }

        var verb = commandText.Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries);
        var name = verb.Length >= 2 ? $"{verb[0]} {verb[1]}" : verb[0];
        throw new UserFacingException(
            $"'kusto query' runs KQL queries, not control commands like '{name}'. " +
            "Use 'kusto database list' for databases, 'kusto table list' for tables, and 'kusto table show <table>' for a table's schema. " +
            "Other control commands aren't supported by this CLI.");
    }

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
