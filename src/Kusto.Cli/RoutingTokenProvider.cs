namespace Kusto.Cli;

/// <summary>
/// Routes token acquisition to the correct provider based on the resolved cluster's
/// authentication mode. WAM-configured clusters go to the WAM provider, named-login clusters
/// (including clusters using the default login) go to the login provider, and everything else
/// uses the default (<c>DefaultAzureCredential</c>) provider. WAM and login providers never fall
/// back to the default provider: their failures propagate so the user gets an actionable sign-in
/// error rather than a silent attempt with a different identity.
/// </summary>
public sealed class RoutingTokenProvider(ITokenProvider defaultProvider, ITokenProvider wamProvider, ITokenProvider? loginProvider = null) : ITokenProvider
{
    private readonly ITokenProvider _defaultProvider = defaultProvider;
    private readonly ITokenProvider _wamProvider = wamProvider;
    private readonly ITokenProvider? _loginProvider = loginProvider;

    public Task<string> GetTokenAsync(ResolvedCluster cluster, CancellationToken cancellationToken)
    {
        if (ClusterAuthenticationModes.IsWam(cluster.Authentication))
        {
            return _wamProvider.GetTokenAsync(cluster, cancellationToken);
        }

        if (ClusterAuthenticationModes.IsLogin(cluster.Authentication) && _loginProvider is not null)
        {
            return _loginProvider.GetTokenAsync(cluster, cancellationToken);
        }

        if (ClusterAuthenticationModes.IsDefault(cluster.Authentication))
        {
            return _defaultProvider.GetTokenAsync(cluster, cancellationToken);
        }

        throw new UserFacingException(
            $"Cluster '{cluster.Name ?? cluster.Url}' has unsupported authentication mode '{cluster.Authentication.Mode}'.");
    }
}
