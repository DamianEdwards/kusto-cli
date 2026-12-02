namespace Kusto.Cli.Tests;

public sealed class ConnectionResolverTests
{
    private readonly KustoConnectionResolver _resolver = new();

    [Fact]
    public void ResolveCluster_UsesDefaultClusterWhenNoOverride()
    {
        var config = new KustoConfig
        {
            DefaultClusterUrl = "https://help.kusto.windows.net",
            Clusters =
            [
                new KnownCluster { Name = "help", Url = "https://help.kusto.windows.net" }
            ]
        };

        var resolved = _resolver.ResolveCluster(config, null);
        Assert.Equal("help", resolved.Name);
        Assert.Equal("https://help.kusto.windows.net", resolved.Url);
    }

    [Theory]
    [InlineData("help", "help", "https://help.kusto.windows.net")]
    [InlineData("https://help.kusto.windows.net/", "help", "https://help.kusto.windows.net")]
    [InlineData("help.kusto.windows.net", "help", "https://help.kusto.windows.net")]
    [InlineData("samples.kusto.windows.net", null, "https://samples.kusto.windows.net")]
    [InlineData("samples.westus.kusto.windows.net", null, "https://samples.westus.kusto.windows.net")]
    [InlineData("samples", null, "https://samples.kusto.windows.net")]
    [InlineData("samples.westus", null, "https://samples.westus.kusto.windows.net")]
    [InlineData("other.kusto.usgovcloudapi.net", null, "https://other.kusto.usgovcloudapi.net")]
    [InlineData("adx.contoso.example.com", null, "https://adx.contoso.example.com")]
    public void ResolveCluster_AcceptsNamesUrlsHostsAndShortNames(string reference, string? expectedName, string expectedUrl)
    {
        var config = new KustoConfig
        {
            Clusters = [new KnownCluster { Name = "help", Url = "https://help.kusto.windows.net" }]
        };

        var resolved = _resolver.ResolveCluster(config, reference);

        Assert.Equal(expectedName, resolved.Name);
        Assert.Equal(expectedUrl, resolved.Url);
    }

    [Fact]
    public void ResolveCluster_ShortNameThatExpandsToSavedClusterKeepsItsAuthentication()
    {
        var config = new KustoConfig
        {
            Clusters =
            [
                new KnownCluster
                {
                    Name = "mine",
                    Url = "https://samples.westus.kusto.windows.net",
                    Authentication = new ClusterAuthentication { Mode = ClusterAuthenticationModes.Wam }
                }
            ]
        };

        var resolved = _resolver.ResolveCluster(config, "samples.westus");

        Assert.Equal("mine", resolved.Name);
        Assert.True(ClusterAuthenticationModes.IsWam(resolved.Authentication));
    }

    [Theory]
    [InlineData("not a cluster")]
    [InlineData("ftp://help.kusto.windows.net")]
    [InlineData("help/Samples")]
    public void ResolveCluster_RejectsUnusableReferencesWithActionableError(string reference)
    {
        var error = Assert.Throws<UserFacingException>(() => _resolver.ResolveCluster(new KustoConfig(), reference));

        Assert.Contains("kusto cluster add", error.Message);
        Assert.Contains("https://", error.Message);
    }

    [Fact]
    public void ResolveDatabase_UsesClusterDefault()
    {
        var config = new KustoConfig
        {
            DefaultDatabases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["https://help.kusto.windows.net"] = "Samples"
            }
        };

        var resolved = _resolver.ResolveDatabase(config, "https://help.kusto.windows.net", null);
        Assert.Equal("Samples", resolved);
    }

    [Fact]
    public void ResolveDatabase_UsesExplicitOverride()
    {
        var config = new KustoConfig();
        var resolved = _resolver.ResolveDatabase(config, "https://help.kusto.windows.net", "ExplicitDb");
        Assert.Equal("ExplicitDb", resolved);
    }
}
