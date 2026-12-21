using System.Text.Json;

namespace Kusto.Cli;

/// <summary>
/// Parses and validates the per-cluster authentication arguments (<c>--auth</c>,
/// <c>--tenant</c>, <c>--account</c>) used by <c>cluster add</c> and <c>cluster login</c>.
/// Produces a normalized <see cref="ClusterAuthentication"/> (or <c>null</c> for the default
/// flow). WAM requires both a GUID tenant and a UPN-style account.
/// </summary>
internal static class ClusterAuthenticationParser
{
    /// <summary>
    /// Parses the arguments for <c>cluster add</c>. Returns <c>null</c> for the default flow.
    /// </summary>
    public static ClusterAuthentication? ParseForAdd(string? authMode, string? tenant, string? account, string? login = null)
    {
        login = Trim(login);
        var mode = authMode is null && login is not null ? ClusterAuthenticationModes.Login : NormalizeMode(authMode);
        tenant = Trim(tenant);
        account = Trim(account);

        if (login is not null && mode != ClusterAuthenticationModes.Login)
        {
            throw new UserFacingException("'--login' can't be combined with '--auth default' or '--auth wam'.");
        }

        switch (mode)
        {
            case ClusterAuthenticationModes.Default:
                if (tenant is not null || account is not null)
                {
                    throw new UserFacingException("'--tenant' and '--account' are only valid with '--auth wam'.");
                }

                return null;

            case ClusterAuthenticationModes.Login:
                if (tenant is not null || account is not null)
                {
                    throw new UserFacingException(
                        "'--tenant' and '--account' belong to the login, not the cluster. Set them with 'kusto auth login <name> --tenant <tenant> --account <user@domain>'.");
                }

                if (login is null)
                {
                    throw new UserFacingException("Login authentication requires '--login <name>'. Run 'kusto auth list' to see logins.");
                }

                return new ClusterAuthentication
                {
                    Mode = ClusterAuthenticationModes.Login,
                    Login = LoginProfiles.ValidateName(login)
                };

            case ClusterAuthenticationModes.Wam:
                if (tenant is null || account is null)
                {
                    throw new UserFacingException("WAM authentication requires both '--tenant' and '--account'.");
                }

                tenant = NormalizeTenant(tenant);
                ValidateAccount(account);
                return new ClusterAuthentication
                {
                    Mode = ClusterAuthenticationModes.Wam,
                    TenantId = tenant,
                    Account = account
                };

            default:
                throw new UserFacingException(
                    $"Unknown authentication mode '{authMode}'. Valid values are 'default', 'wam', or 'login'.");
        }
    }

    /// <summary>
    /// Resolves the effective WAM authentication for <c>cluster login</c>, layering any
    /// provided <c>--tenant</c>/<c>--account</c> overrides on top of the cluster's existing
    /// configuration. The result is always a fully-populated WAM descriptor.
    /// </summary>
    public static ClusterAuthentication ResolveForLogin(ClusterAuthentication? existing, string? tenant, string? account)
    {
        tenant = Trim(tenant);
        account = Trim(account);

        var existingIsWam = ClusterAuthenticationModes.IsWam(existing);
        var effectiveTenant = tenant ?? (existingIsWam ? Trim(existing!.TenantId) : null);
        var effectiveAccount = account ?? (existingIsWam ? Trim(existing!.Account) : null);

        if (effectiveTenant is null || effectiveAccount is null)
        {
            throw new UserFacingException(
                "WAM login requires a tenant and account. Provide them with '--tenant <tenantId> --account <user@domain>'; they are saved for future logins.");
        }

        effectiveTenant = NormalizeTenant(effectiveTenant);
        ValidateAccount(effectiveAccount);
        return new ClusterAuthentication
        {
            Mode = ClusterAuthenticationModes.Wam,
            TenantId = effectiveTenant,
            Account = effectiveAccount,
            ExtensionData = existingIsWam && existing!.ExtensionData is not null
                ? new Dictionary<string, JsonElement>(existing.ExtensionData, StringComparer.Ordinal)
                : null
        };
    }

    private static string NormalizeMode(string? authMode) =>
        string.IsNullOrWhiteSpace(authMode) ? ClusterAuthenticationModes.Default : authMode.Trim().ToLowerInvariant();

    private static string? Trim(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string NormalizeTenant(string tenant)
    {
        if (!Guid.TryParse(tenant, out var tenantId))
        {
            throw new UserFacingException(
                $"'--tenant' must be a tenant GUID (for example '00000000-0000-0000-0000-000000000000'). '{tenant}' is not a valid GUID.");
        }

        return tenantId.ToString("D");
    }

    private static void ValidateAccount(string account)
    {
        var atIndex = account.IndexOf('@');
        if (atIndex <= 0 || atIndex >= account.Length - 1 || account.IndexOf('@', atIndex + 1) >= 0)
        {
            throw new UserFacingException(
                $"'--account' must be a user principal name in the form 'user@domain'. '{account}' is not valid.");
        }
    }
}
