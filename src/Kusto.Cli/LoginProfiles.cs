using Azure.Identity;

namespace Kusto.Cli;

public static class LoginConstants
{
    /// <summary>
    /// Azure CLI's public client application ID. It is a Microsoft first-party public client that is
    /// preauthorized for Azure Data Explorer in every tenant, so signing in with it doesn't need a per-tenant
    /// app registration or admin consent. It's also the default client ID Azure Identity uses for interactive
    /// browser and device-code sign-in.
    /// </summary>
    public const string ClientId = "04b07795-8ddb-461a-bbee-02f9e1bf7b46";

    /// <summary>Overrides the client ID for logins that don't save their own (<c>auth login --client-id</c>).</summary>
    public const string ClientIdEnvironmentVariable = "KUSTO_LOGIN_CLIENT_ID";

    /// <summary>Tenant placeholder for a login whose tenant is resolved from the account's home tenant on first sign-in.</summary>
    public const string OrganizationsTenant = "organizations";
}

public static class LoginClouds
{
    public const string Public = "public";
    public const string UsGovernment = "usgovernment";
    public const string China = "china";

    public static readonly string[] All = [Public, UsGovernment, China];

    public static string Normalize(string? cloud)
    {
        var normalized = string.IsNullOrWhiteSpace(cloud) ? Public : cloud.Trim().ToLowerInvariant();
        if (!All.Contains(normalized, StringComparer.Ordinal))
        {
            throw new UserFacingException($"Unknown cloud '{cloud}'. Valid values are: {string.Join(", ", All)}.");
        }

        return normalized;
    }

    public static Uri GetAuthorityHost(string cloud) => Normalize(cloud) switch
    {
        UsGovernment => AzureAuthorityHosts.AzureGovernment,
        China => AzureAuthorityHosts.AzureChina,
        _ => AzureAuthorityHosts.AzurePublicCloud
    };

    // Entra hosts that are aliases of one cloud (MSAL's instance-discovery metadata). Sign-in records carry MSAL's
    // preferred host, which isn't always the configured authority host (for example login.partner.microsoftonline.cn
    // for login.chinacloudapi.cn).
    private static readonly string[][] AuthorityAliases =
    [
        ["login.microsoftonline.com", "login.windows.net", "login.microsoft.com", "sts.windows.net"],
        ["login.microsoftonline.us", "login.usgovcloudapi.net"],
        ["login.partner.microsoftonline.cn", "login.chinacloudapi.cn"]
    ];

    /// <summary>Whether two Entra authority hosts are the same host or aliases of the same cloud.</summary>
    public static bool IsSameAuthorityHost(string host, string expectedHost)
    {
        host = host.Trim();
        expectedHost = expectedHost.Trim();
        if (string.Equals(host, expectedHost, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return AuthorityAliases.Any(aliases =>
            aliases.Contains(host, StringComparer.OrdinalIgnoreCase) &&
            aliases.Contains(expectedHost, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>The Kusto scope requested at sign-in, before any specific cluster is contacted.</summary>
    public static string GetKustoScope(string cloud) => Normalize(cloud) switch
    {
        UsGovernment => "https://kusto.kusto.usgovcloudapi.net/.default",
        China => "https://kusto.kusto.chinacloudapi.cn/.default",
        _ => "https://kusto.kusto.windows.net/.default"
    };
}

internal static class LoginProfiles
{
    private const int MaxNameLength = 64;

    public static KnownLogin? Find(KustoConfig config, string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || config.Logins is null)
        {
            return null;
        }

        var trimmed = name.Trim();
        return config.Logins.FirstOrDefault(login => string.Equals(login.Name, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    public static KnownLogin Require(KustoConfig config, string name) =>
        Find(config, name) ?? throw new UserFacingException(
            $"Login '{name}' is not defined. Create it with 'kusto auth login {name} --tenant <tenant>' or run 'kusto auth list'.");

    /// <summary>
    /// The public client ID a login signs in with: the login's saved client ID, else <c>KUSTO_LOGIN_CLIENT_ID</c>,
    /// else Azure CLI's client ID.
    /// </summary>
    public static string GetClientId(KnownLogin login) =>
        login.ClientId ?? GetClientIdOverride() ?? LoginConstants.ClientId;

    /// <summary>The <c>KUSTO_LOGIN_CLIENT_ID</c> value, validated as a GUID, or <c>null</c> when unset.</summary>
    public static string? GetClientIdOverride()
    {
        var value = Environment.GetEnvironmentVariable(LoginConstants.ClientIdEnvironmentVariable);
        return string.IsNullOrWhiteSpace(value) ? null : NormalizeClientId(value, LoginConstants.ClientIdEnvironmentVariable);
    }

    public static string NormalizeClientId(string clientId, string source)
    {
        if (!Guid.TryParse(clientId.Trim(), out var parsed))
        {
            throw new UserFacingException($"{source} must be an application (client) ID GUID. '{clientId}' is not valid.");
        }

        return parsed.ToString("D");
    }

    public static string ValidateName(string? name)
    {
        var trimmed = name?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 || trimmed.Length > MaxNameLength ||
            !char.IsAsciiLetterOrDigit(trimmed[0]) ||
            !trimmed.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.'))
        {
            throw new UserFacingException(
                $"'{name}' is not a valid login name. Use up to {MaxNameLength} letters, digits, '-', '_', or '.', starting with a letter or digit.");
        }

        return trimmed;
    }

    /// <summary>
    /// Normalizes a <c>--tenant</c> value: a tenant GUID, a verified domain (for example <c>contoso.com</c>), or
    /// <c>organizations</c> to use the account's home tenant. Domains are resolved to the tenant GUID at sign-in.
    /// </summary>
    public static string NormalizeTenant(string? tenant)
    {
        var trimmed = tenant?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 || string.Equals(trimmed, LoginConstants.OrganizationsTenant, StringComparison.OrdinalIgnoreCase))
        {
            return LoginConstants.OrganizationsTenant;
        }

        if (Guid.TryParse(trimmed, out var tenantId))
        {
            return tenantId.ToString("D");
        }

        if (trimmed.Contains('.', StringComparison.Ordinal) && Uri.CheckHostName(trimmed) == UriHostNameType.Dns)
        {
            return trimmed.ToLowerInvariant();
        }

        throw new UserFacingException(
            $"'--tenant' must be a tenant GUID, a tenant domain such as 'contoso.onmicrosoft.com', or 'organizations'. '{tenant}' is not valid.");
    }

    public static bool IsTenantGuid(string tenant) => Guid.TryParse(tenant, out _);
}
