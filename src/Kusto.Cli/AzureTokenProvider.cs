using Azure.Core;
using Azure.Identity;

namespace Kusto.Cli;

public sealed class AzureTokenProvider : ITokenProvider
{
    private readonly Func<Uri, TokenCredential> _credentialFactory;

    public AzureTokenProvider()
        : this(CreateCredential)
    {
    }

    internal AzureTokenProvider(Func<Uri, TokenCredential> credentialFactory)
    {
        _credentialFactory = credentialFactory;
    }

    public async Task<string> GetTokenAsync(ResolvedCluster cluster, CancellationToken cancellationToken)
    {
        var cloud = KustoCloudEnvironmentResolver.ResolveForAuthentication(cluster.Url);
        var credential = _credentialFactory(cloud.AuthorityHost);
        try
        {
            var token = await credential.GetTokenAsync(new TokenRequestContext([cloud.Scope]), cancellationToken);
            return token.Token;
        }
        catch (AuthenticationFailedException ex) when (ex is not AuthenticationRequiredException)
        {
            throw new UserFacingException($"{ErrorMapper.Map(ex)} {DefaultAuthenticationGuidance.SuggestNamedLogin(cluster)}", ex);
        }
    }

    private static TokenCredential CreateCredential(Uri authorityHost)
    {
        return new DefaultAzureCredential(CreateDefaultCredentialOptions(authorityHost));
    }

    internal static DefaultAzureCredentialOptions CreateDefaultCredentialOptions(Uri authorityHost)
    {
        return new DefaultAzureCredentialOptions
        {
            AuthorityHost = authorityHost,
            ExcludeBrokerCredential = true,
            ExcludeVisualStudioCodeCredential = true
        };
    }
}
