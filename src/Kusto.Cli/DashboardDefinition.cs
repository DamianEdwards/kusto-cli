using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kusto.Cli;

internal static class DashboardDefinition
{
    private const string ExplorerHost = "dataexplorer.azure.com";
    private const string SchemaPrefix = $"https://{ExplorerHost}/static/d/schema/";

    public static Uri GetUrl(Guid id) => new($"https://{ExplorerHost}/dashboards/{id:D}");

    public static Guid ParseId(string reference, bool hasSavedDashboards = false) =>
        TryParseId(reference, out var id)
            ? id
            : throw new UserFacingException(hasSavedDashboards
                ? $"'{reference}' is not a saved dashboard name, dashboard UUID, or Azure Data Explorer dashboard URL. See 'kusto dashboard list --saved'."
                : "Provide a dashboard UUID or an HTTPS Azure Data Explorer dashboard URL, or save one with 'kusto dashboard add <name> <id-or-url>'.");

    public static bool TryParseId(string reference, out Guid id)
    {
        if (Guid.TryParseExact(reference, "D", out id) && id != Guid.Empty)
        {
            return true;
        }

        if (Uri.TryCreate(reference, UriKind.Absolute, out var uri) &&
            uri.Scheme == Uri.UriSchemeHttps && uri.Host == ExplorerHost &&
            uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
            uri.AbsolutePath.StartsWith("/dashboards/", StringComparison.Ordinal) &&
            Guid.TryParseExact(uri.AbsolutePath["/dashboards/".Length..].TrimEnd('/'), "D", out id) &&
            id != Guid.Empty)
        {
            return true;
        }

        id = Guid.Empty;
        return false;
    }

    public static async Task<JsonObject> ReadAsync(string path, TextReader stdin, CancellationToken cancellationToken)
    {
        string text;
        try
        {
            text = path == "-"
                ? await stdin.ReadToEndAsync(cancellationToken)
                : await File.ReadAllTextAsync(path, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new UserFacingException($"Could not read dashboard JSON from '{path}'. Check the path and permissions.", ex);
        }

        try
        {
            return JsonNode.Parse(text) as JsonObject
                ?? throw new UserFacingException("Dashboard JSON must be a JSON object.");
        }
        catch (JsonException ex)
        {
            throw new UserFacingException($"Invalid dashboard JSON (line {ex.LineNumber + 1}, byte {ex.BytePositionInLine + 1}).", ex);
        }
    }

    public static string? GetString(JsonObject dashboard, string name) =>
        dashboard[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    public static string GetVersion(JsonObject dashboard)
    {
        var version = GetString(dashboard, "schema_version");
        if (version is null && dashboard["schema_version"] is JsonValue value && value.TryGetValue<int>(out var number))
        {
            version = number.ToString(CultureInfo.InvariantCulture);
        }

        if (version is null || version.Length == 0 || !version.All(char.IsAsciiDigit))
        {
            throw new UserFacingException("Dashboard JSON must specify a numeric 'schema_version'.");
        }

        if (dashboard.ContainsKey("$schema") && GetString(dashboard, "$schema") != GetSchemaUrl(version))
        {
            throw new UserFacingException("The '$schema' URL must match the published ADX schema for 'schema_version'.");
        }

        return version;
    }

    public static string GetSchemaUrl(string version) => $"{SchemaPrefix}{version}/dashboard.json";

    public static JsonObject ToPortable(JsonObject dashboard)
    {
        var portable = (JsonObject)dashboard.DeepClone();
        foreach (var property in new[] { "createdAt", "createdBy", "isDashboardEditor", "updatedTimestamp" })
        {
            portable.Remove(property);
        }

        portable.Remove("$schema");
        portable["$schema"] = GetSchemaUrl(GetVersion(portable));
        return portable;
    }

    public static JsonObject PrepareCreate(JsonObject dashboard)
    {
        var definition = PrepareWrite(dashboard);
        definition.Remove("id");
        definition.Remove("eTag");
        return definition;
    }

    public static JsonObject PrepareUpdate(JsonObject dashboard, Guid id, string? explicitTag)
    {
        if (dashboard.ContainsKey("id") &&
            (!Guid.TryParseExact(GetString(dashboard, "id"), "D", out var embeddedId) || embeddedId != id))
        {
            throw new UserFacingException("The dashboard JSON 'id' does not match the target dashboard.");
        }

        var embeddedTag = GetString(dashboard, "eTag");
        if (dashboard.ContainsKey("eTag") && string.IsNullOrWhiteSpace(embeddedTag))
        {
            throw new UserFacingException("The dashboard JSON 'eTag' must be a non-empty string.");
        }

        if (embeddedTag is not null && explicitTag is not null && embeddedTag != explicitTag)
        {
            throw new UserFacingException("The dashboard JSON 'eTag' does not match --etag.");
        }

        var eTag = explicitTag ?? embeddedTag;
        if (string.IsNullOrWhiteSpace(eTag))
        {
            throw new UserFacingException("Update requires the original eTag in the file or via --etag. Start from 'kusto dashboard export <id>'.");
        }

        var definition = PrepareWrite(dashboard);
        definition["id"] = id.ToString("D");
        definition["eTag"] = eTag;
        return definition;
    }

    private static JsonObject PrepareWrite(JsonObject dashboard)
    {
        GetVersion(dashboard);
        if (string.IsNullOrWhiteSpace(GetString(dashboard, "title")))
        {
            throw new UserFacingException("Dashboard JSON must specify a non-empty 'title' string.");
        }

        var definition = ToPortable(dashboard);
        definition.Remove("$schema");
        return definition;
    }
}
