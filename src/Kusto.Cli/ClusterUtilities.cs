using System.Text.Json;

namespace Kusto.Cli;

public static class ClusterUtilities
{
    // Fixed Kusto hostnames that front ADX as a proxy (ADE / AzureMonitor / Aria / security
    // platform). Unlike classic ADX clusters (e.g., *.kusto.windows.net), a request to these
    // hosts may carry a workspace- or resource-specific path that MUST be preserved end-to-end;
    // collapsing to the bare hostname causes the proxy to reject the request
    // (e.g., InvalidClusterHostName from prod-adxproxy).
    //
    // Source: the AllowedKustoHostnames entries in the public well-known Kusto endpoints list
    // shipped with the official Azure Data Explorer SDKs (MIT). The list below is the union
    // across all sovereign clouds. The azure-kusto-python copy is the superset authoritative
    // reference today:
    //   https://github.com/Azure/azure-kusto-python/blob/master/azure-kusto-data/azure/kusto/data/wellKnownKustoEndpoints.json
    // Mirrored (and kept in sync) by azure-kusto-go:
    //   https://github.com/Azure/azure-kusto-go/blob/master/azkustodata/trusted_endpoints/well_known_kusto_endpoints.json
    private static readonly HashSet<string> ProxyHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        // Public cloud (login.microsoftonline.com)
        "ade.applicationinsights.io",
        "ade.loganalytics.io",
        "adx.aimon.applicationinsights.azure.com",
        "adx.applicationinsights.azure.com",
        "adx.int.applicationinsights.azure.com",
        "adx.int.loganalytics.azure.com",
        "adx.int.monitor.azure.com",
        "adx.loganalytics.azure.com",
        "adx.monitor.azure.com",
        "kusto.aria.microsoft.com",
        "eu.kusto.aria.microsoft.com",
        "api.securityplatform.microsoft.com",

        // US Government (Fairfax)
        "adx.applicationinsights.azure.us",
        "adx.loganalytics.azure.us",
        "adx.monitor.azure.us",

        // China (Mooncake)
        "adx.applicationinsights.azure.cn",
        "adx.loganalytics.azure.cn",
        "adx.monitor.azure.cn",

        // US Nat (EagleX)
        "adx.applicationinsights.azure.eaglex.ic.gov",
        "adx.loganalytics.azure.eaglex.ic.gov",
        "adx.monitor.azure.eaglex.ic.gov",

        // US Sec (scloud)
        "adx.applicationinsights.azure.microsoft.scloud",
        "adx.loganalytics.azure.microsoft.scloud",
        "adx.monitor.azure.microsoft.scloud",

        // France sovereign (Bleu)
        "adx.applicationinsights.azure.fr",
        "adx.loganalytics.azure.fr",
        "adx.monitor.azure.fr",

        // Germany sovereign (Delos)
        "adx.applicationinsights.azure.de",
        "adx.loganalytics.azure.de",
        "adx.monitor.azure.de",

        // Singapore sovereign (GovSG)
        "adx.applicationinsights.azure.sg",
        "adx.loganalytics.azure.sg",
        "adx.monitor.azure.sg",
    };

    public static string NormalizeClusterUrl(string clusterUrl)
    {
        if (!Uri.TryCreate(clusterUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new UserFacingException($"'{clusterUrl}' is not a valid cluster URL.");
        }

        if (IsProxyHost(uri.Host) && uri.AbsolutePath.Length > 1)
        {
            var builder = new UriBuilder(uri)
            {
                Query = string.Empty,
                Fragment = string.Empty,
            };

            return builder.Uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        }

        return uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
    }

    public static bool IsProxyHost(string host) => ProxyHosts.Contains(host);

    /// <summary>
    /// Whether the CLI may contact (and send a token to) a cluster URL it found in stored data rather than one the user
    /// typed: a saved cluster, or an https URL on a known Kusto cloud domain or proxy host. Bulk maintenance commands
    /// such as <c>notes purge</c> skip anything else, so an imported scope can't steer a token to an arbitrary host.
    /// </summary>
    public static bool IsTrustedClusterUrl(KustoConfig config, string clusterUrl)
    {
        if (FindKnownCluster(config, clusterUrl) is not null)
        {
            return true;
        }

        return Uri.TryCreate(clusterUrl, UriKind.Absolute, out var uri) &&
            uri.Scheme == Uri.UriSchemeHttps &&
            (IsProxyHost(uri.Host) || KustoCloudEnvironmentResolver.TryResolve(clusterUrl) is not null);
    }

    /// <summary>
    /// Rejects non-https cluster URLs in imported files, unless the URL is a saved cluster (for example a local
    /// emulator the user added on purpose).
    /// </summary>
    public static void EnsureImportableClusterUrl(KustoConfig config, string clusterUrl, string source)
    {
        if (Uri.TryCreate(clusterUrl, UriKind.Absolute, out var uri) &&
            uri.Scheme != Uri.UriSchemeHttps &&
            FindKnownCluster(config, clusterUrl) is null)
        {
            throw new UserFacingException(
                $"{source} contains the cluster URL '{clusterUrl}', which doesn't use https. Only https cluster URLs (or saved clusters) can be imported.");
        }
    }

    /// <summary>
    /// Resolves a <see cref="ResolvedCluster"/> (including any saved authentication
    /// descriptor) for a raw cluster URL. Used by maintenance paths that operate on
    /// stored cluster URLs rather than a user-supplied cluster reference so that the
    /// correct per-cluster authentication is applied per request.
    /// </summary>
    public static ResolvedCluster ResolveClusterForUrl(KustoConfig config, string clusterUrl)
    {
        var normalized = NormalizeClusterUrl(clusterUrl);
        var known = FindKnownCluster(config, normalized);
        return new ResolvedCluster(known?.Name, normalized, LoginProfiles.GetEffectiveAuthentication(config, known));
    }

    private static ClusterAuthentication? NormalizeAuthentication(
        ClusterAuthentication? authentication,
        bool validateAuthentication)
    {
        if (authentication is null)
        {
            return null;
        }

        if (!validateAuthentication)
        {
            return new ClusterAuthentication
            {
                Mode = authentication.Mode?.Trim() ?? ClusterAuthenticationModes.Default,
                TenantId = string.IsNullOrWhiteSpace(authentication.TenantId)
                    ? null
                    : authentication.TenantId.Trim(),
                Account = string.IsNullOrWhiteSpace(authentication.Account)
                    ? null
                    : authentication.Account.Trim(),
                Login = string.IsNullOrWhiteSpace(authentication.Login)
                    ? null
                    : authentication.Login.Trim(),
                ExtensionData = authentication.ExtensionData is null
                    ? null
                    : new Dictionary<string, JsonElement>(
                        authentication.ExtensionData,
                        StringComparer.Ordinal)
            };
        }

        return ClusterAuthenticationParser.ParseForAdd(
            authentication.Mode,
            authentication.TenantId,
            authentication.Account,
            authentication.Login);
    }

    /// <summary>
    /// Resolves a user-supplied cluster reference without consulting the default cluster. Accepted, in order:
    /// a saved cluster name, an absolute http(s) URL, the host of a saved cluster, a bare Kusto host such as
    /// <c>help.kusto.windows.net</c>, and finally a short name such as <c>help</c> or <c>help.westus</c>, which
    /// expands to <c>https://help[.westus].kusto.windows.net</c>. Saved clusters keep their authentication;
    /// anything else uses default authentication.
    /// </summary>
    public static ResolvedCluster ResolveClusterReference(KustoConfig config, string clusterReference)
    {
        var trimmed = clusterReference?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            throw new UserFacingException("A cluster name, URL, or host is required.");
        }

        var url = TryExpandClusterReference(config, trimmed, out var known)
            ?? throw new UserFacingException(
                $"Cluster '{trimmed}' is not a saved cluster name, cluster URL, or host. Pass the full URL (for example --cluster https://help.kusto.windows.net), " +
                "or save it with 'kusto cluster add <name> <url>'. Run 'kusto cluster list' to see saved clusters.");
        return new ResolvedCluster(known?.Name, url, LoginProfiles.GetEffectiveAuthentication(config, known));
    }

    private static string? TryExpandClusterReference(KustoConfig config, string reference, out KnownCluster? known)
    {
        known = FindKnownCluster(config, reference);
        if (known is not null)
        {
            return NormalizeClusterUrl(known.Url);
        }

        string candidateUrl;
        if (reference.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(reference, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                return null;
            }

            candidateUrl = reference;
        }
        else if (reference.Contains('/', StringComparison.Ordinal) || Uri.CheckHostName(reference) != UriHostNameType.Dns)
        {
            return null;
        }
        else
        {
            var byHost = config.Clusters.FirstOrDefault(cluster =>
                Uri.TryCreate(cluster.Url, UriKind.Absolute, out var clusterUri) &&
                string.Equals(clusterUri.Host, reference, StringComparison.OrdinalIgnoreCase));
            if (byHost is not null)
            {
                known = byHost;
                return NormalizeClusterUrl(byHost.Url);
            }

            candidateUrl = IsBareHost(reference)
                ? $"https://{reference}"
                : $"https://{reference}.kusto.windows.net";
        }

        var normalized = NormalizeClusterUrl(candidateUrl);
        known = FindKnownCluster(config, normalized);
        return normalized;
    }

    /// <summary>
    /// A dotted name is a full host when it ends with a known Kusto domain, is a known proxy host, or has at least
    /// two dots (for example <c>adx.contoso.com</c>). Anything shorter, like <c>help</c> or <c>help.westus</c>, is a
    /// short cluster name under <c>kusto.windows.net</c>.
    /// </summary>
    private static bool IsBareHost(string host)
        => IsProxyHost(host) ||
           KustoCloudEnvironmentResolver.TryResolve($"https://{host}") is not null ||
           host.Count(character => character == '.') >= 2;

    public static KnownCluster? FindKnownCluster(KustoConfig config, string clusterReference)
    {
        foreach (var cluster in config.Clusters)
        {
            if (string.Equals(cluster.Name, clusterReference, StringComparison.OrdinalIgnoreCase))
            {
                return cluster;
            }
        }

        if (Uri.TryCreate(clusterReference, UriKind.Absolute, out var referenceUri) &&
            (referenceUri.Scheme == Uri.UriSchemeHttps || referenceUri.Scheme == Uri.UriSchemeHttp))
        {
            var normalizedReference = NormalizeClusterUrl(clusterReference);
            foreach (var cluster in config.Clusters)
            {
                if (string.Equals(NormalizeClusterUrl(cluster.Url), normalizedReference, StringComparison.OrdinalIgnoreCase))
                {
                    return cluster;
                }
            }
        }

        return null;
    }

    public static KustoConfig NormalizeConfig(
        KustoConfig? config,
        bool validateAuthentication = true)
    {
        if (config is null)
        {
            return new KustoConfig();
        }

        config.Clusters ??= [];
        config.SchemaCache ??= new SchemaCacheConfig();
        config.SchemaCache.Overrides ??= [];
        config.SchemaCache.Path = string.IsNullOrWhiteSpace(config.SchemaCache.Path)
            ? null
            : config.SchemaCache.Path.Trim();

        var normalizedDatabases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (config.DefaultDatabases is not null)
        {
            foreach (var pair in config.DefaultDatabases)
            {
                if (string.IsNullOrWhiteSpace(pair.Key) || string.IsNullOrWhiteSpace(pair.Value))
                {
                    continue;
                }

                normalizedDatabases[NormalizeClusterUrl(pair.Key)] = pair.Value;
            }
        }

        config.DefaultDatabases = normalizedDatabases;
        if (!string.IsNullOrWhiteSpace(config.DefaultClusterUrl))
        {
            config.DefaultClusterUrl = NormalizeClusterUrl(config.DefaultClusterUrl);
        }

        for (var i = 0; i < config.Clusters.Count; i++)
        {
            var current = config.Clusters[i];
            current.Name = current.Name.Trim();
            current.Url = NormalizeClusterUrl(current.Url);
            current.Authentication = NormalizeAuthentication(
                current.Authentication,
                validateAuthentication);
        }

        if (config.Logins is not null)
        {
            config.Logins = config.Logins
                .Where(login => !string.IsNullOrWhiteSpace(login.Name))
                .Select(login => new KnownLogin
                {
                    Name = login.Name.Trim(),
                    TenantId = string.IsNullOrWhiteSpace(login.TenantId) ? LoginConstants.OrganizationsTenant : login.TenantId.Trim(),
                    Account = string.IsNullOrWhiteSpace(login.Account) ? null : login.Account.Trim(),
                    Cloud = string.IsNullOrWhiteSpace(login.Cloud) ? LoginClouds.Public : login.Cloud.Trim().ToLowerInvariant()
                })
                .ToList();
            if (config.Logins.Count == 0)
            {
                config.Logins = null;
            }
        }

        config.DefaultLogin = string.IsNullOrWhiteSpace(config.DefaultLogin) ? null : config.DefaultLogin.Trim();

        var normalizedOverrides = new List<SchemaCacheOverride>();
        foreach (var current in config.SchemaCache.Overrides)
        {
            if (string.IsNullOrWhiteSpace(current.ClusterUrl) ||
                string.IsNullOrWhiteSpace(current.Database))
            {
                continue;
            }

            normalizedOverrides.Add(new SchemaCacheOverride
            {
                ClusterUrl = NormalizeClusterUrl(current.ClusterUrl),
                Database = current.Database.Trim(),
                TtlSeconds = current.TtlSeconds
            });
        }

        config.SchemaCache.Overrides = normalizedOverrides;
        config.Dashboards = DashboardReferences.Normalize(config.Dashboards);

        return config;
    }
}
