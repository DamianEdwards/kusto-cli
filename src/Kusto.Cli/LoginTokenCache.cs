using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Extensions.Msal;

namespace Kusto.Cli;

/// <summary>Removes signed-in accounts from the CLI-owned login token cache.</summary>
internal interface ILoginTokenCache
{
    /// <summary>Removes <paramref name="account"/>'s tokens for <paramref name="clientId"/>. Returns whether any were removed.</summary>
    Task<bool> RemoveAccountAsync(string tokenCacheName, string clientId, Uri authorityHost, string account, CancellationToken cancellationToken);
}

/// <summary>
/// Opens the persistent cache Azure Identity writes for <c>TokenCachePersistenceOptions.Name</c> and removes an
/// account through MSAL. Storage settings mirror Azure Identity's: <c>&lt;name&gt;.nocae</c> and <c>&lt;name&gt;.cae</c>
/// caches in <c>~/.IdentityService</c> (local app data), protected with DPAPI, the macOS Keychain, or a Linux keyring.
/// </summary>
internal sealed class LoginTokenCache : ILoginTokenCache
{
    private const string KeychainService = "Microsoft.Developer.IdentityService";
    private const string KeyringSchema = "msal.cache";
    private const string KeyringCollection = "default";
    private static readonly KeyValuePair<string, string> KeyringAttribute1 = new("MsalClientID", "Microsoft.Developer.IdentityService");
    private static readonly KeyValuePair<string, string> KeyringAttribute2 = new("Microsoft.Developer.IdentityService", "1.0.0.0");
    private static readonly string[] CacheSuffixes = [".nocae", ".cae"];

    private static string CacheDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), ".IdentityService");

    public async Task<bool> RemoveAccountAsync(
        string tokenCacheName,
        string clientId,
        Uri authorityHost,
        string account,
        CancellationToken cancellationToken)
    {
        var removed = false;
        foreach (var suffix in CacheSuffixes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = tokenCacheName + suffix;
            var properties = new StorageCreationPropertiesBuilder(name, CacheDirectory)
                .WithMacKeyChain(KeychainService, name)
                .WithLinuxKeyring(KeyringSchema, KeyringCollection, name, KeyringAttribute1, KeyringAttribute2)
                .Build();

            var application = PublicClientApplicationBuilder.Create(clientId)
                .WithAuthority(new Uri(authorityHost, LoginConstants.OrganizationsTenant))
                .Build();
            var helper = await MsalCacheHelper.CreateAsync(properties);
            helper.RegisterCache(application.UserTokenCache);
            try
            {
                foreach (var cached in await application.GetAccountsAsync())
                {
                    if (string.Equals(cached.Username?.Trim(), account, StringComparison.OrdinalIgnoreCase))
                    {
                        await application.RemoveAsync(cached);
                        removed = true;
                    }
                }
            }
            finally
            {
                helper.UnregisterCache(application.UserTokenCache);
            }
        }

        return removed;
    }
}
