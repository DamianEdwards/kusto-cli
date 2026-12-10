using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;

namespace Kusto.Cli;

internal static class DashboardSchemaValidator
{
    private static readonly Lazy<JsonSchema> Schema20 = new(() => Load("20"));
    private static readonly Lazy<JsonSchema> Schema93 = new(() => Load("93"));

    public static string Validate(JsonObject input)
    {
        var version = DashboardDefinition.GetVersion(input);
        return FindProblem(input, version) is { } problem
            ? throw new UserFacingException(problem)
            : version;
    }

    /// <summary>
    /// Returns a schema problem for a definition whose version is bundled, or null when it is valid or its
    /// version isn't bundled (so newer service versions aren't reported as errors).
    /// </summary>
    public static string? TryFindProblem(JsonObject input)
    {
        try
        {
            var version = DashboardDefinition.GetVersion(input);
            return version is "20" or "93" ? FindProblem(input, version) : null;
        }
        catch (UserFacingException ex)
        {
            return ex.Message;
        }
    }

    private static string? FindProblem(JsonObject input, string version)
    {
        var schema = version switch
        {
            "20" => Schema20.Value,
            "93" => Schema93.Value,
            _ => throw new UserFacingException($"ADX dashboard schema v{version} is not bundled. Supported versions: 20, 93.")
        };

        using var document = JsonDocument.Parse(input.ToJsonString());
        var result = schema.Evaluate(document.RootElement, new EvaluationOptions
        {
            OutputFormat = Json.Schema.OutputFormat.Hierarchical,
            RequireFormatValidation = true
        });
        if (result.IsValid)
        {
            return null;
        }

        var errors = new List<string>();
        CollectErrors(result, errors);
        return $"Dashboard definition failed schema v{version} validation: {string.Join("; ", errors.Distinct().Take(5))}.";
    }

    // Keywords that only aggregate subschema results; the subschema errors themselves are more useful.
    private static readonly HashSet<string> AggregateKeywords =
        new(StringComparer.Ordinal) { "properties", "items", "allOf", "$ref", "if", "then", "else", "additionalProperties" };

    /// <summary>
    /// Walks only failing nodes, so branches of a <c>oneOf</c>/<c>anyOf</c> that another branch satisfied aren't reported.
    /// </summary>
    private static void CollectErrors(EvaluationResults node, List<string> errors)
    {
        if (node.IsValid)
        {
            return;
        }

        foreach (var keyword in node.Errors?.Keys ?? Enumerable.Empty<string>())
        {
            if (!AggregateKeywords.Contains(keyword))
            {
                var path = node.InstanceLocation.ToString();
                errors.Add($"{(path.Length > 0 ? path : "/")}: failed '{keyword}'");
            }
        }

        foreach (var child in node.Details ?? [])
        {
            CollectErrors(child, errors);
        }
    }

    private static JsonSchema Load(string version)
    {
        using var stream = typeof(DashboardSchemaValidator).Assembly.GetManifestResourceStream($"Kusto.Cli.DashboardSchemas.v{version}.json")
            ?? throw new InvalidOperationException($"The bundled dashboard schema v{version} is missing.");
        using var document = JsonDocument.Parse(stream);
        return JsonSchema.Build(document.RootElement.Clone(), new BuildOptions { SchemaRegistry = new() });
    }
}
