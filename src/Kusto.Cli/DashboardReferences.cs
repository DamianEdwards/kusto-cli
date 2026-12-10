using System.Text.RegularExpressions;

namespace Kusto.Cli;

/// <summary>Resolves saved dashboard names, UUIDs, and Data Explorer dashboard URLs to dashboard IDs.</summary>
internal static partial class DashboardReferences
{
    public static Guid Resolve(KustoConfig config, string reference) =>
        Find(config, reference) is { } saved
            ? Guid.ParseExact(saved.Id, "D")
            : DashboardDefinition.ParseId(reference.Trim(), hasSavedDashboards: config.Dashboards is { Count: > 0 });

    /// <summary>Finds a saved dashboard by name (case-insensitive), or by the ID a UUID or URL resolves to.</summary>
    public static KnownDashboard? Find(KustoConfig config, string reference)
    {
        if (config.Dashboards is not { Count: > 0 } dashboards)
        {
            return null;
        }

        var trimmed = reference.Trim();
        var byName = dashboards.FirstOrDefault(dashboard => string.Equals(dashboard.Name, trimmed, StringComparison.OrdinalIgnoreCase));
        if (byName is not null || !DashboardDefinition.TryParseId(trimmed, out var id))
        {
            return byName;
        }

        return FindById(config, id);
    }

    public static KnownDashboard? FindById(KustoConfig config, Guid id) =>
        config.Dashboards?.FirstOrDefault(dashboard => dashboard.Id == id.ToString("D"));

    public static void EnsureCanSave(KustoConfig config, string name, Guid id)
    {
        if (!NamePattern().IsMatch(name))
        {
            throw new UserFacingException(
                $"'{name}' is not a valid dashboard name. Use up to 64 letters, digits, '-', '_', or '.', starting with a letter.");
        }

        if (config.Dashboards?.FirstOrDefault(dashboard => string.Equals(dashboard.Name, name, StringComparison.OrdinalIgnoreCase)) is { } existing)
        {
            throw new UserFacingException($"A dashboard named '{existing.Name}' is already saved. Remove it first with 'kusto dashboard remove {existing.Name}'.");
        }

        if (id != Guid.Empty && FindById(config, id) is { } sameDashboard)
        {
            throw new UserFacingException($"Dashboard '{id:D}' is already saved as '{sameDashboard.Name}'.");
        }
    }

    public static List<KnownDashboard>? Normalize(List<KnownDashboard>? dashboards)
    {
        if (dashboards is null)
        {
            return null;
        }

        foreach (var dashboard in dashboards)
        {
            dashboard.Name = dashboard.Name?.Trim() ?? string.Empty;
            dashboard.Id = Guid.TryParse(dashboard.Id, out var id) ? id.ToString("D") : dashboard.Id?.Trim() ?? string.Empty;
            dashboard.Title = string.IsNullOrWhiteSpace(dashboard.Title) ? null : dashboard.Title.Trim();
            dashboard.Description = string.IsNullOrWhiteSpace(dashboard.Description) ? null : dashboard.Description.Trim();
        }

        dashboards.RemoveAll(dashboard => dashboard.Name.Length == 0 || !Guid.TryParseExact(dashboard.Id, "D", out _));
        return dashboards.Count == 0 ? null : dashboards;
    }

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9_.-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();
}
