using Azure.Core;
using Azure.Identity;

namespace Kusto.Cli.Tests;

public sealed class AzureTokenProviderTests
{
    [Fact]
    public async Task GetTokenAsync_UsGovernmentCluster_UsesGovernmentAuthorityAndScope()
    {
        Uri? authorityHost = null;
        TokenRequestContext? requestContext = null;
        var provider = new AzureTokenProvider(authority =>
        {
            authorityHost = authority;
            return new RecordingTokenCredential(context =>
            {
                requestContext = context;
                return new AccessToken("gov-token", DateTimeOffset.UtcNow.AddMinutes(5));
            });
        });

        var token = await provider.GetTokenAsync(new ResolvedCluster(null, "https://mycluster.kusto.usgovcloudapi.net"), CancellationToken.None);

        Assert.Equal("gov-token", token);
        Assert.Equal(AzureAuthorityHosts.AzureGovernment.AbsoluteUri, authorityHost?.AbsoluteUri);
        Assert.Equal("https://kusto.kusto.usgovcloudapi.net/.default", Assert.Single(requestContext!.Value.Scopes));
    }

    [Fact]
    public async Task GetTokenAsync_UnknownCluster_FallsBackToPublicCloud()
    {
        Uri? authorityHost = null;
        TokenRequestContext? requestContext = null;
        var provider = new AzureTokenProvider(authority =>
        {
            authorityHost = authority;
            return new RecordingTokenCredential(context =>
            {
                requestContext = context;
                return new AccessToken("public-token", DateTimeOffset.UtcNow.AddMinutes(5));
            });
        });

        var token = await provider.GetTokenAsync(new ResolvedCluster(null, "https://example.com"), CancellationToken.None);

        Assert.Equal("public-token", token);
        Assert.Equal(AzureAuthorityHosts.AzurePublicCloud.AbsoluteUri, authorityHost?.AbsoluteUri);
        Assert.Equal("https://kusto.kusto.windows.net/.default", Assert.Single(requestContext!.Value.Scopes));
    }

    [Fact]
    public async Task GetTokenAsync_CredentialFailure_KeepsAzLoginGuidanceAndSuggestsNamedLogin()
    {
        var provider = new AzureTokenProvider(_ => new RecordingTokenCredential(_ => throw new CredentialUnavailableException("no credential")));

        var exception = await Assert.ThrowsAsync<UserFacingException>(() =>
            provider.GetTokenAsync(new ResolvedCluster("help", "https://help.kusto.windows.net"), CancellationToken.None));

        Assert.Contains("az login", exception.Message, StringComparison.Ordinal);
        Assert.Contains("kusto cluster set-login help <name>", exception.Message, StringComparison.Ordinal);
        Assert.IsType<CredentialUnavailableException>(exception.InnerException);
    }

    [Fact]
    public void CreateDefaultCredentialOptions_PreservesNonBrokerCredentialChain()
    {
        var options = AzureTokenProvider.CreateDefaultCredentialOptions(AzureAuthorityHosts.AzurePublicCloud);

        Assert.Equal(AzureAuthorityHosts.AzurePublicCloud.AbsoluteUri, options.AuthorityHost.AbsoluteUri);
        Assert.True(options.ExcludeBrokerCredential);
        Assert.True(options.ExcludeVisualStudioCodeCredential);
    }

    private sealed class RecordingTokenCredential(Func<TokenRequestContext, AccessToken> tokenFactory) : TokenCredential
    {
        private readonly Func<TokenRequestContext, AccessToken> _tokenFactory = tokenFactory;

        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            return _tokenFactory(requestContext);
        }

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            return new ValueTask<AccessToken>(_tokenFactory(requestContext));
        }
    }
}
