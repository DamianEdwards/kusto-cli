using System.Globalization;

namespace Kusto.Cli;

/// <summary>
/// A parsed compact note reference such as <c>global#2</c>, <c>help#1</c>, <c>help/Samples#3</c>, or
/// <c>help/Samples/StormEvents#1</c>.
/// </summary>
public sealed record NoteReference(NoteScope Scope, int Id);

/// <summary>
/// Formats and parses compact note references and resolves the cluster labels they use.
/// The cluster part is the configured cluster name when one maps to the URL, else the cluster host.
/// </summary>
public static class NoteReferences
{
    public const string GlobalToken = "global";

    /// <summary>
    /// Returns the short label used for a cluster in refs and suggested commands: the configured
    /// name when one maps to <paramref name="clusterUrl"/>, else the host (or the full URL for
    /// proxy clusters whose URL includes a path).
    /// </summary>
    public static string GetClusterLabel(KustoConfig config, string clusterUrl)
    {
        var normalized = ClusterUtilities.NormalizeClusterUrl(clusterUrl);
        var known = config.Clusters.FirstOrDefault(cluster =>
            string.Equals(ClusterUtilities.NormalizeClusterUrl(cluster.Url), normalized, StringComparison.OrdinalIgnoreCase));
        if (known is not null && IsUsableRefSegment(known.Name) && !string.Equals(known.Name, GlobalToken, StringComparison.OrdinalIgnoreCase))
        {
            return known.Name;
        }

        var uri = new Uri(normalized);
        return uri.AbsolutePath.Length > 1 ? normalized : uri.Host;
    }

    /// <summary>
    /// Formats the ref for a note, or returns <see langword="null"/> when the scope can't be expressed
    /// compactly (names containing '/' or '#', or a proxy cluster URL without a configured name).
    /// </summary>
    public static string? TryFormat(KustoConfig config, NoteScope scope, int id)
    {
        var prefix = TryFormatScope(config, scope);
        return prefix is null ? null : $"{prefix}#{id.ToString(CultureInfo.InvariantCulture)}";
    }

    public static string? TryFormatScope(KustoConfig config, NoteScope scope)
    {
        if (scope.Kind == NoteScopeKind.Global)
        {
            return GlobalToken;
        }

        var cluster = GetClusterLabel(config, scope.ClusterUrl!);
        if (!IsUsableRefSegment(cluster) ||
            (scope.Database is not null && !IsUsableRefSegment(scope.Database)) ||
            (scope.Table is not null && !IsUsableRefSegment(scope.Table)))
        {
            return null;
        }

        return scope.Kind switch
        {
            NoteScopeKind.Cluster => cluster,
            NoteScopeKind.Database => $"{cluster}/{scope.Database}",
            _ => $"{cluster}/{scope.Database}/{scope.Table}"
        };
    }

    /// <summary>
    /// Returns a human-readable scope label such as <c>database help/Samples</c>.
    /// </summary>
    public static string DescribeScope(KustoConfig config, NoteScope scope)
    {
        if (scope.Kind == NoteScopeKind.Global)
        {
            return GlobalToken;
        }

        var cluster = GetClusterLabel(config, scope.ClusterUrl!);
        return scope.Kind switch
        {
            NoteScopeKind.Cluster => $"cluster {cluster}",
            NoteScopeKind.Database => $"database {cluster}/{scope.Database}",
            _ => $"table {cluster}/{scope.Database}/{scope.Table}"
        };
    }

    public static NoteReference Parse(KustoConfig config, string reference)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            throw new UserFacingException("A note reference is required, for example 'global#1' or '<cluster>/<database>#2'.");
        }

        var trimmed = reference.Trim();
        var hashIndex = trimmed.LastIndexOf('#');
        if (hashIndex <= 0 || hashIndex == trimmed.Length - 1)
        {
            throw InvalidReference(trimmed);
        }

        if (!int.TryParse(trimmed.AsSpan(hashIndex + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
        {
            throw new UserFacingException($"The note number in '{trimmed}' must be a positive integer.");
        }

        var scopePart = trimmed[..hashIndex];
        if (string.Equals(scopePart, GlobalToken, StringComparison.OrdinalIgnoreCase))
        {
            return new NoteReference(NoteScope.Global, id);
        }

        var segments = scopePart.Split('/');
        if (segments.Length > 3 || segments.Any(string.IsNullOrWhiteSpace))
        {
            throw InvalidReference(trimmed);
        }

        var clusterUrl = ResolveClusterReference(config, segments[0]);
        var scope = NoteScope.Create(
            clusterUrl,
            segments.Length > 1 ? segments[1] : null,
            segments.Length > 2 ? segments[2] : null);
        return new NoteReference(scope, id);
    }

    /// <summary>
    /// Resolves a configured cluster name, cluster URL, or cluster host to a normalized URL
    /// without consulting the default cluster.
    /// </summary>
    public static string ResolveClusterReference(KustoConfig config, string clusterReference)
    {
        var trimmed = clusterReference.Trim();
        var known = ClusterUtilities.FindKnownCluster(config, trimmed);
        if (known is not null)
        {
            return ClusterUtilities.NormalizeClusterUrl(known.Url);
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
        {
            return ClusterUtilities.NormalizeClusterUrl(trimmed);
        }

        var byHost = config.Clusters.FirstOrDefault(cluster =>
            Uri.TryCreate(cluster.Url, UriKind.Absolute, out var clusterUri) &&
            string.Equals(clusterUri.Host, trimmed, StringComparison.OrdinalIgnoreCase));
        if (byHost is not null)
        {
            return ClusterUtilities.NormalizeClusterUrl(byHost.Url);
        }

        if (trimmed.Contains('.', StringComparison.Ordinal) &&
            !trimmed.Contains('/', StringComparison.Ordinal) &&
            Uri.CheckHostName(trimmed) != UriHostNameType.Unknown)
        {
            return ClusterUtilities.NormalizeClusterUrl($"https://{trimmed}");
        }

        throw new UserFacingException($"Cluster '{trimmed}' is not a saved cluster name, cluster URL, or host. Run 'kusto cluster list' to see saved clusters.");
    }

    private static bool IsUsableRefSegment(string value)
        => !string.IsNullOrWhiteSpace(value) &&
           !value.Contains('/', StringComparison.Ordinal) &&
           !value.Contains('#', StringComparison.Ordinal) &&
           value.Trim().Length == value.Length;

    private static UserFacingException InvalidReference(string reference)
        => new($"'{reference}' is not a valid note reference. Use 'global#<n>', '<cluster>#<n>', '<cluster>/<database>#<n>', or '<cluster>/<database>/<table>#<n>' as shown by 'kusto notes list'.");
}
