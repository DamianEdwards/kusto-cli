using System.Collections.Concurrent;
using Azure.Core;
using Azure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Extensions.Msal;

namespace Kusto.Cli;

/// <summary>Non-secret parameters for building a login credential.</summary>
internal sealed class LoginCredentialRequest
{
    public required string ClientId { get; init; }
    public required string TenantId { get; init; }
    public required Uri AuthorityHost { get; init; }
    public required string TokenCacheName { get; init; }
    public string? LoginHint { get; init; }
    public AuthenticationRecord? AuthenticationRecord { get; init; }
    /// <summary>Silent credentials never show UI; missing or expired sign-ins throw <see cref="AuthenticationRequiredException"/>.</summary>
    public bool Silent { get; init; }
    public bool UseDeviceCode { get; init; }
    public Action<string>? DeviceCodeMessage { get; init; }
}

internal interface ILoginCredential
{
    Task<AuthenticationRecord> AuthenticateAsync(TokenRequestContext context, CancellationToken cancellationToken);
    ValueTask<AccessToken> GetTokenAsync(TokenRequestContext context, CancellationToken cancellationToken);
}

internal interface ILoginCredentialFactory
{
    ILoginCredential Create(LoginCredentialRequest request);
}

/// <summary>
/// Builds Azure Identity public-client credentials (Azure CLI's client ID unless overridden) with a CLI-owned,
/// OS-protected persistent token cache. Interactive sign-in uses the system browser (or device code); silent
/// credentials reuse the stored <see cref="AuthenticationRecord"/> and never prompt.
/// </summary>
internal sealed class LoginCredentialFactory : ILoginCredentialFactory
{
    public ILoginCredential Create(LoginCredentialRequest request)
    {
        var cache = new TokenCachePersistenceOptions { Name = request.TokenCacheName };
        TokenCredential credential = request.UseDeviceCode && !request.Silent
            ? new DeviceCodeCredential(new DeviceCodeCredentialOptions
            {
                ClientId = request.ClientId,
                TenantId = request.TenantId,
                AuthorityHost = request.AuthorityHost,
                TokenCachePersistenceOptions = cache,
                DeviceCodeCallback = (info, _) =>
                {
                    request.DeviceCodeMessage?.Invoke(info.Message);
                    return Task.CompletedTask;
                }
            })
            : new InteractiveBrowserCredential(new InteractiveBrowserCredentialOptions
            {
                ClientId = request.ClientId,
                TenantId = request.TenantId,
                AuthorityHost = request.AuthorityHost,
                LoginHint = request.LoginHint,
                TokenCachePersistenceOptions = cache,
                AuthenticationRecord = request.AuthenticationRecord,
                DisableAutomaticAuthentication = request.Silent
            });

        return new Credential(credential);
    }

    private sealed class Credential(TokenCredential credential) : ILoginCredential
    {
        public Task<AuthenticationRecord> AuthenticateAsync(TokenRequestContext context, CancellationToken cancellationToken) =>
            credential switch
            {
                InteractiveBrowserCredential browser => browser.AuthenticateAsync(context, cancellationToken),
                DeviceCodeCredential deviceCode => deviceCode.AuthenticateAsync(context, cancellationToken),
                _ => throw new InvalidOperationException("Unsupported login credential.")
            };

        public ValueTask<AccessToken> GetTokenAsync(TokenRequestContext context, CancellationToken cancellationToken) =>
            credential.GetTokenAsync(context, cancellationToken);
    }
}

internal sealed class LoginRequest
{
    /// <summary>Value of <c>--client-id</c> that resets a login to the default client ID.</summary>
    public const string DefaultClientId = "default";

    public string? Tenant { get; init; }
    public string? Account { get; init; }
    public string? Cloud { get; init; }
    /// <summary>Client ID GUID to save with the login, <see cref="DefaultClientId"/> to clear it, or null to keep it.</summary>
    public string? ClientId { get; init; }
    public bool UseDeviceCode { get; init; }
}

internal interface ILoginAuthenticator
{
    /// <summary>Signs in interactively and returns the login to save. Does not modify <paramref name="config"/>.</summary>
    Task<KnownLogin> LoginAsync(KustoConfig config, string name, LoginRequest request, CancellationToken cancellationToken);
    Task<bool> LogoutAsync(KustoConfig config, KnownLogin login, CancellationToken cancellationToken);
    Task<bool> IsSignedInAsync(KnownLogin login, CancellationToken cancellationToken);
}

internal static class LoginErrors
{
    public static UserFacingException LoginRequired(string loginName, Exception? inner = null) =>
        new($"Login '{loginName}' isn't signed in or its sign-in has expired. Run 'kusto auth login {loginName}' to sign in.", inner);

    public static UserFacingException SecureStorageUnavailable(Exception inner) =>
        new("The OS-protected token cache isn't available (Windows DPAPI, macOS Keychain, or a Linux keyring via libsecret). " +
            "Make sure a keyring is running and unlocked, then try again.", inner);

    public static bool IsSecureStorageFailure(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is MsalCachePersistenceException)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether a failed silent token request was caused by the network or a temporary Entra ID outage rather than an
    /// expired or revoked sign-in, so signing in again wouldn't help.
    /// </summary>
    public static bool IsTransientFailure(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            switch (current)
            {
                case MsalUiRequiredException:
                    return false;
                case MsalServiceException service when service.StatusCode is 429 or >= 500:
                case MsalException msal when msal.IsRetryable ||
                    msal.ErrorCode is MsalError.RequestTimeout or MsalError.ServiceNotAvailable:
                case HttpRequestException:
                case TimeoutException:
                case System.Net.Sockets.SocketException:
                    return true;
            }
        }

        return false;
    }

    public static UserFacingException TransientFailure(string loginName, Exception inner) =>
        new($"Couldn't reach Microsoft Entra ID to refresh the sign-in for login '{loginName}': {LoginAuthenticator.FirstLine(inner.Message)} " +
            "Check your network connection and try again.", inner);
}

internal sealed class LoginAuthenticator(
    ILoginCredentialFactory credentialFactory,
    IAuthenticationRecordStore recordStore,
    ILoginTokenCache tokenCache,
    string tokenCacheName,
    TextWriter messageWriter,
    ILogger logger) : ILoginAuthenticator
{
    public async Task<KnownLogin> LoginAsync(KustoConfig config, string name, LoginRequest request, CancellationToken cancellationToken)
    {
        name = LoginProfiles.ValidateName(name);
        var existing = LoginProfiles.Find(config, name);
        var tenant = request.Tenant is not null
            ? LoginProfiles.NormalizeTenant(request.Tenant)
            : existing?.TenantId ?? LoginConstants.OrganizationsTenant;
        var account = string.IsNullOrWhiteSpace(request.Account) ? existing?.Account : request.Account.Trim();
        if (account is not null)
        {
            ValidateAccount(account);
        }

        var cloud = LoginClouds.Normalize(request.Cloud ?? existing?.Cloud);
        var authorityHost = LoginClouds.GetAuthorityHost(cloud);
        var context = new TokenRequestContext([LoginClouds.GetKustoScope(cloud)]);
        var savedClientId = request.ClientId switch
        {
            null => existing?.ClientId,
            _ when string.Equals(request.ClientId.Trim(), LoginRequest.DefaultClientId, StringComparison.OrdinalIgnoreCase) => null,
            _ => LoginProfiles.NormalizeClientId(request.ClientId, "'--client-id'")
        };
        var clientId = savedClientId ?? LoginProfiles.GetClientIdOverride() ?? LoginConstants.ClientId;

        var credential = credentialFactory.Create(new LoginCredentialRequest
        {
            ClientId = clientId,
            TenantId = tenant,
            AuthorityHost = authorityHost,
            TokenCacheName = tokenCacheName,
            LoginHint = account,
            UseDeviceCode = request.UseDeviceCode,
            DeviceCodeMessage = message => messageWriter.WriteLine(message)
        });

        AuthenticationRecord record;
        try
        {
            record = await credential.AuthenticateAsync(context, cancellationToken);
        }
        catch (Exception ex) when (LoginErrors.IsSecureStorageFailure(ex))
        {
            throw LoginErrors.SecureStorageUnavailable(ex);
        }
        catch (AuthenticationFailedException ex)
        {
            logger.LogDebug(ex, "Interactive sign-in failed for login {Login}.", name);
            throw new UserFacingException(
                $"Sign-in for login '{name}' didn't complete: {FirstLine(ex.Message)}",
                ex);
        }

        var resolvedTenant = ValidateRecord(name, record, tenant, account, clientId, authorityHost);
        var resolvedAccount = record.Username.Trim();
        var login = new KnownLogin
        {
            Name = existing?.Name ?? name,
            TenantId = resolvedTenant,
            Account = resolvedAccount,
            Cloud = cloud,
            ClientId = savedClientId
        };

        // Prove a fresh, silent credential can use the persisted sign-in, the same way queries will.
        await GetTokenSilentlyAsync(login, record, context, cancellationToken);
        await recordStore.SaveAsync(CreateKey(login), record, cancellationToken);

        if (existing is not null && !UsesSameCachedAccount(existing, login))
        {
            // The login moved to another account, client, or cloud; drop the old account's tokens if nothing uses them.
            try
            {
                await RemoveCachedAccountIfUnusedAsync(config, existing, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Couldn't remove the previous account's tokens for login {Login}.", login.Name);
            }
        }

        return login;
    }

    public async Task<bool> LogoutAsync(KustoConfig config, KnownLogin login, CancellationToken cancellationToken)
    {
        bool removedTokens;
        try
        {
            removedTokens = await RemoveCachedAccountIfUnusedAsync(config, login, cancellationToken);
        }
        catch (Exception ex) when (LoginErrors.IsSecureStorageFailure(ex))
        {
            throw LoginErrors.SecureStorageUnavailable(ex);
        }

        var removedRecord = await recordStore.DeleteAsync(CreateKey(login), cancellationToken);
        return removedRecord || removedTokens;
    }

    /// <summary>
    /// Removes <paramref name="login"/>'s account from the token cache unless another login signs in as the same
    /// account with the same client in the same cloud (for example a guest login in another tenant), since they share
    /// the account's refresh token.
    /// </summary>
    private async Task<bool> RemoveCachedAccountIfUnusedAsync(KustoConfig config, KnownLogin login, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(login.Account))
        {
            return false;
        }

        var shared = config.Logins?.Any(other =>
            !string.Equals(other.Name, login.Name, StringComparison.OrdinalIgnoreCase) &&
            UsesSameCachedAccount(other, login)) == true;
        if (shared)
        {
            logger.LogDebug("Keeping cached tokens for {Account}; another login uses the same account.", login.Account);
            return false;
        }

        return await tokenCache.RemoveAccountAsync(
            tokenCacheName,
            LoginProfiles.GetClientId(login),
            LoginClouds.GetAuthorityHost(login.Cloud),
            login.Account,
            cancellationToken);
    }

    private static bool UsesSameCachedAccount(KnownLogin first, KnownLogin second) =>
        first.Account is not null &&
        string.Equals(first.Account, second.Account, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(LoginClouds.Normalize(first.Cloud), LoginClouds.Normalize(second.Cloud), StringComparison.Ordinal) &&
        string.Equals(LoginProfiles.GetClientId(first), LoginProfiles.GetClientId(second), StringComparison.OrdinalIgnoreCase);

    public async Task<bool> IsSignedInAsync(KnownLogin login, CancellationToken cancellationToken) =>
        login.Account is not null &&
        LoginProfiles.IsTenantGuid(login.TenantId) &&
        await recordStore.TryLoadAsync(CreateKey(login), cancellationToken) is not null;

    internal static AuthenticationRecordKey CreateKey(KnownLogin login) =>
        AuthenticationRecordKey.ForLogin(
            login.Name,
            login.TenantId,
            login.Account ?? string.Empty,
            LoginProfiles.GetClientId(login),
            LoginClouds.GetAuthorityHost(login.Cloud).Host);

    private async Task GetTokenSilentlyAsync(
        KnownLogin login,
        AuthenticationRecord record,
        TokenRequestContext context,
        CancellationToken cancellationToken)
    {
        var silent = credentialFactory.Create(new LoginCredentialRequest
        {
            ClientId = LoginProfiles.GetClientId(login),
            TenantId = login.TenantId,
            AuthorityHost = LoginClouds.GetAuthorityHost(login.Cloud),
            TokenCacheName = tokenCacheName,
            AuthenticationRecord = record,
            Silent = true
        });

        AccessToken token;
        try
        {
            token = await silent.GetTokenAsync(context, cancellationToken);
        }
        catch (Exception ex) when (LoginErrors.IsSecureStorageFailure(ex))
        {
            throw LoginErrors.SecureStorageUnavailable(ex);
        }
        catch (AuthenticationFailedException ex)
        {
            throw new UserFacingException(
                $"Signed in to login '{login.Name}', but a token couldn't be acquired from the saved sign-in: {FirstLine(ex.Message)}",
                ex);
        }

        if (!JwtTokenClaims.HasTenant(token.Token, login.TenantId))
        {
            throw new UserFacingException(
                $"Signed in to login '{login.Name}', but the token was issued by a different tenant than '{login.TenantId}'.");
        }
    }

    private static string ValidateRecord(string name, AuthenticationRecord record, string tenant, string? account, string clientId, Uri authorityHost)
    {
        if (string.IsNullOrWhiteSpace(record.Username) || string.IsNullOrWhiteSpace(record.HomeAccountId))
        {
            throw new UserFacingException($"Sign-in for login '{name}' didn't return an account.");
        }

        if (account is not null && !string.Equals(record.Username.Trim(), account, StringComparison.OrdinalIgnoreCase))
        {
            throw new UserFacingException(
                $"You signed in as '{record.Username}', but login '{name}' is for '{account}'. Sign in with that account, or pass '--account {record.Username}' to change the login's account.");
        }

        if (!LoginProfiles.IsTenantGuid(record.TenantId ?? string.Empty))
        {
            throw new UserFacingException($"Sign-in for login '{name}' didn't return a tenant ID.");
        }

        var resolvedTenant = Guid.Parse(record.TenantId!).ToString("D");
        if (LoginProfiles.IsTenantGuid(tenant) && !string.Equals(resolvedTenant, tenant, StringComparison.OrdinalIgnoreCase))
        {
            throw new UserFacingException(
                $"Sign-in for login '{name}' returned tenant '{resolvedTenant}', not the requested tenant '{tenant}'.");
        }

        if (!string.Equals(record.ClientId?.Trim(), clientId, StringComparison.OrdinalIgnoreCase))
        {
            throw new UserFacingException($"Sign-in for login '{name}' returned an unexpected client ID.");
        }

        if (!string.IsNullOrWhiteSpace(record.Authority) &&
            !LoginClouds.IsSameAuthorityHost(record.Authority, authorityHost.Host))
        {
            throw new UserFacingException($"Sign-in for login '{name}' returned an unexpected sign-in authority.");
        }

        return resolvedTenant;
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

    internal static string FirstLine(string message)
    {
        var line = message.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        return string.IsNullOrWhiteSpace(line) ? "unknown error." : line;
    }
}

/// <summary>
/// Query-time token provider for clusters that use a named login. Strictly silent: it uses the login's stored
/// sign-in record and the CLI's protected token cache, never shows UI, and never falls back to another credential.
/// </summary>
internal sealed class LoginTokenProvider(
    IConfigStore configStore,
    ILoginCredentialFactory credentialFactory,
    IAuthenticationRecordStore recordStore,
    string tokenCacheName,
    ILogger logger) : ITokenProvider
{
    private readonly ConcurrentDictionary<string, ILoginCredential> _credentials = new(StringComparer.OrdinalIgnoreCase);
    private KustoConfig? _config;

    public async Task<string> GetTokenAsync(ResolvedCluster cluster, CancellationToken cancellationToken)
    {
        var loginName = cluster.Authentication.Login?.Trim();
        var clusterLabel = cluster.Name ?? cluster.Url;
        if (string.IsNullOrWhiteSpace(loginName))
        {
            throw new UserFacingException(
                $"Cluster '{clusterLabel}' uses login authentication but doesn't name a login. Set one with 'kusto cluster set-login {clusterLabel} <login>'.");
        }

        _config ??= await configStore.LoadAsync(cancellationToken);
        var login = LoginProfiles.Find(_config, loginName) ?? throw new UserFacingException(
            $"Cluster '{clusterLabel}' uses login '{loginName}', which isn't defined. Create it with 'kusto auth login {loginName} --tenant <tenant>'.");

        if (login.Account is null || !LoginProfiles.IsTenantGuid(login.TenantId))
        {
            throw LoginErrors.LoginRequired(login.Name);
        }

        var cloud = KustoCloudEnvironmentResolver.ResolveForAuthentication(cluster.Url);
        var authorityHost = LoginClouds.GetAuthorityHost(login.Cloud);
        if (cloud.AuthorityHost != authorityHost)
        {
            throw new UserFacingException(
                $"Cluster '{clusterLabel}' is in a different cloud than login '{login.Name}' ({login.Cloud}). Use a login for the cluster's cloud ('kusto auth login <name> --cloud <cloud>').");
        }

        if (!_credentials.TryGetValue(login.Name, out var credential))
        {
            var record = await recordStore.TryLoadAsync(LoginAuthenticator.CreateKey(login), cancellationToken)
                ?? throw LoginErrors.LoginRequired(login.Name);
            credential = credentialFactory.Create(new LoginCredentialRequest
            {
                ClientId = LoginProfiles.GetClientId(login),
                TenantId = login.TenantId,
                AuthorityHost = authorityHost,
                TokenCacheName = tokenCacheName,
                AuthenticationRecord = record,
                Silent = true
            });
            _credentials[login.Name] = credential;
        }

        AccessToken token;
        try
        {
            token = await credential.GetTokenAsync(new TokenRequestContext([cloud.Scope]), cancellationToken);
        }
        catch (Exception ex) when (LoginErrors.IsSecureStorageFailure(ex))
        {
            throw LoginErrors.SecureStorageUnavailable(ex);
        }
        catch (AuthenticationRequiredException ex)
        {
            throw LoginErrors.LoginRequired(login.Name, ex);
        }
        catch (CredentialUnavailableException ex)
        {
            throw LoginErrors.LoginRequired(login.Name, ex);
        }
        catch (AuthenticationFailedException ex) when (LoginErrors.IsTransientFailure(ex))
        {
            logger.LogDebug(ex, "Silent token acquisition for login {Login} failed with a transient error.", login.Name);
            throw LoginErrors.TransientFailure(login.Name, ex);
        }
        catch (AuthenticationFailedException ex)
        {
            logger.LogDebug(ex, "Silent token acquisition failed for login {Login}.", login.Name);
            throw new UserFacingException(
                $"Authentication with login '{login.Name}' failed: {LoginAuthenticator.FirstLine(ex.Message)} Run 'kusto auth login {login.Name}' to sign in again.",
                ex);
        }

        if (!JwtTokenClaims.HasTenant(token.Token, login.TenantId))
        {
            throw new UserFacingException(
                $"The token for login '{login.Name}' was issued by a different tenant than '{login.TenantId}'. Run 'kusto auth login {login.Name}' to sign in again.");
        }

        return token.Token;
    }
}
