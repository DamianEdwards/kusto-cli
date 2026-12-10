using System.Text;
using System.Text.Json.Nodes;

namespace Kusto.Cli;

/// <summary>Builds stderr hints for <c>kusto dashboard</c> commands from local config and already-fetched dashboard JSON.</summary>
internal static class DashboardHints
{
    private const string AgentPrefix = "AI agents: ";
    private const int MaxDataSources = 2;

    /// <summary>Suggests saving a dashboard that was referenced by UUID or URL rather than a saved name.</summary>
    public static CliHint BuildSaveHint(Guid id, string? title, bool isAgent)
    {
        var command = $"kusto dashboard add {SuggestName(title)} {id:D} --description \"...\"";
        var text = isAgent
            ? $"{AgentPrefix}this dashboard isn't saved. If you'll use it again, ask the user whether to save it under a name for future sessions ('kusto context' lists saved dashboards): {command}"
            : $"Save this dashboard to refer to it by name and see it in 'kusto context': {command}";
        return new CliHint(HintIds.SaveDashboard, id.ToString("D"), text, HintIds.SaveDashboardThrottle);
    }

    /// <summary>
    /// Points at <c>kusto query</c> commands for the dashboard's Kusto data sources so edited tile queries can be
    /// tested before <c>kusto dashboard update</c>. Returns null when no data source has a usable https cluster and database.
    /// </summary>
    public static CliHint? BuildTestQueriesHint(KustoConfig config, Guid id, JsonObject dashboard, bool isAgent)
    {
        var commands = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in (dashboard["dataSources"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var clusterUri = DashboardDefinition.GetString(source, "clusterUri");
            var database = DashboardDefinition.GetString(source, "database");
            if (clusterUri is null || string.IsNullOrWhiteSpace(database) ||
                !Uri.TryCreate(clusterUri, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            {
                continue;
            }

            var clusterUrl = ClusterUtilities.NormalizeClusterUrl(clusterUri);
            if (!seen.Add($"{clusterUrl}|{database}"))
            {
                continue;
            }

            commands.Add($"kusto query \"<tile query>\" --cluster {NotesManager.QuoteArgument(NoteReferences.GetClusterLabel(config, clusterUrl))} --database {NotesManager.QuoteArgument(database.Trim())}");
            if (commands.Count == MaxDataSources)
            {
                break;
            }
        }

        if (commands.Count == 0)
        {
            return null;
        }

        var text = new StringBuilder(isAgent ? $"{AgentPrefix}test edited tile queries before 'kusto dashboard update': " : "Test edited tile queries before updating: ");
        text.Append(string.Join(" or ", commands)).Append('.');
        var variables = GetParameterVariables(dashboard);
        if (variables.Count > 0)
        {
            text.Append($" Dashboard parameters ({string.Join(", ", variables)}) aren't defined there; declare them with 'let' first.");
        }

        return new CliHint(HintIds.TestDashboardQueries, id.ToString("D"), text.ToString(), HintIds.TestDashboardQueriesThrottle);
    }

    internal static string SuggestName(string? title)
    {
        var builder = new StringBuilder();
        foreach (var character in (title ?? string.Empty).Trim())
        {
            if (char.IsAsciiLetterOrDigit(character))
            {
                builder.Append(char.ToLowerInvariant(character));
            }
            else if (builder.Length > 0 && builder[^1] != '-')
            {
                builder.Append('-');
            }

            if (builder.Length == 40)
            {
                break;
            }
        }

        var name = builder.ToString().Trim('-');
        return name.Length > 0 && char.IsAsciiLetter(name[0]) ? name : "<name>";
    }

    private static List<string> GetParameterVariables(JsonObject dashboard)
    {
        var variables = new List<string>();
        foreach (var parameter in (dashboard["parameters"] as JsonArray ?? []).OfType<JsonObject>())
        {
            foreach (var property in new[] { "variableName", "beginVariableName", "endVariableName" })
            {
                if (DashboardDefinition.GetString(parameter, property) is { Length: > 0 } name && !variables.Contains(name, StringComparer.Ordinal))
                {
                    variables.Add(name);
                }
            }
        }

        return variables;
    }
}
