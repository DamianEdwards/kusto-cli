namespace Kusto.Cli;

/// <summary>
/// Routes token acquisition to the correct provider based on the resolved cluster's
/// authentication mode. WAM-configured clusters go to the WAM provider, clusters bound to a named
/// login go to the login provider, and everything else uses the default (<c>DefaultAzureCredential</c>)
/// provider. WAM and login providers never fall
/// back to the default provider: their failures propagate so the user gets an actionable sign-in
/// error rather than a silent attempt with a different identity.
/// </summary>
public sealed class RoutingTokenProvider(ITokenProvider defaultProvider, ITokenProvider wamProvider, ITokenProvider? loginProvider = null) : ITokenProvider
{
    private readonly ITokenProvider _defaultProvider = defaultProvider;
    private readonly ITokenProvider _wamProvider = wamProvider;
    private readonly ITokenProvider? _loginProvider = loginProvider;

    public async Task<string> GetTokenAsync(ResolvedCluster cluster, CancellationToken cancellationToken)
    {
        var mode = ClusterAuthenticationModes.IsWam(cluster.Authentication) ? "wam"
            : ClusterAuthenticationModes.IsLogin(cluster.Authentication) && _loginProvider is not null ? "login"
            : ClusterAuthenticationModes.IsDefault(cluster.Authentication) ? "default"
            : null;
        if (mode is null)
        {
            throw new UserFacingException(
                $"Cluster '{cluster.Name ?? cluster.Url}' has unsupported authentication mode '{cluster.Authentication.Mode}'.");
        }

        using var activity = KustoInstrumentation.ActivitySource.StartActivity("kusto auth token");
        activity?.SetTag("kusto.auth.mode", mode);
        activity?.SetTag("server.address", Uri.TryCreate(cluster.Url, UriKind.Absolute, out var clusterUri) ? clusterUri.Host : null);
        var startTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        var outcome = "failure";
        try
        {
            var provider = mode switch
            {
                "wam" => _wamProvider,
                "login" => _loginProvider!,
                _ => _defaultProvider
            };
            var token = await provider.GetTokenAsync(cluster, cancellationToken);
            outcome = "success";
            return token;
        }
        catch (Exception ex)
        {
            activity?.SetStatus(System.Diagnostics.ActivityStatusCode.Error, ex.GetType().Name);
            throw;
        }
        finally
        {
            KustoInstrumentation.TokenDuration.Record(
                System.Diagnostics.Stopwatch.GetElapsedTime(startTimestamp).TotalSeconds,
                new KeyValuePair<string, object?>("kusto.auth.mode", mode),
                new KeyValuePair<string, object?>("kusto.auth.outcome", outcome));
        }
    }
}
