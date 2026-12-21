using Azure.Core;
using Azure.Identity;
using Microsoft.Extensions.Logging.Abstractions;

namespace Kusto.Cli.Tests;

internal static class LoginTestSupport
{
    public const string HomeTenant = "11111111-1111-1111-1111-111111111111";
    public const string GuestTenant = "33333333-3333-3333-3333-333333333333";
    public const string Account = "user@contoso.com";
    public const string CacheName = "kusto-cli-test-logins";

    public static AuthenticationRecord Record(string tenantId = HomeTenant, string username = Account) =>
        WamTestSupport.CreateRecord(username: username, tenantId: tenantId, clientId: LoginConstants.ClientId);

    public static KnownLogin Login(string name = "work", string tenantId = HomeTenant, string? account = Account, string cloud = LoginClouds.Public) =>
        new() { Name = name, TenantId = tenantId, Account = account, Cloud = cloud };

    public static ResolvedCluster Cluster(string login = "work", string url = "https://help.kusto.windows.net") =>
        new("help", url, new ClusterAuthentication { Mode = ClusterAuthenticationModes.Login, Login = login });

    public static AccessToken Token(string tenantId) =>
        new(WamTestSupport.CreateJwt(tenantId, WamConstants.ExpectedResource), DateTimeOffset.UtcNow.AddHours(1));
}

internal sealed class InMemoryConfigStore(KustoConfig config) : IConfigStore
{
    public KustoConfig Config { get; private set; } = config;

    public Task<KustoConfig> LoadAsync(CancellationToken cancellationToken) => Task.FromResult(Config);

    public Task SaveAsync(KustoConfig config, CancellationToken cancellationToken)
    {
        Config = config;
        return Task.CompletedTask;
    }
}

internal sealed class FakeLoginCredentialFactory : ILoginCredentialFactory
{
    public Func<LoginCredentialRequest, AuthenticationRecord>? OnAuthenticate { get; set; }
    public Func<LoginCredentialRequest, AccessToken>? OnGetToken { get; set; }
    public List<LoginCredentialRequest> Requests { get; } = [];

    public ILoginCredential Create(LoginCredentialRequest request)
    {
        Requests.Add(request);
        return new Credential(request, this);
    }

    private sealed class Credential(LoginCredentialRequest request, FakeLoginCredentialFactory owner) : ILoginCredential
    {
        public Task<AuthenticationRecord> AuthenticateAsync(TokenRequestContext context, CancellationToken cancellationToken) =>
            Task.FromResult((owner.OnAuthenticate ?? throw new InvalidOperationException("AuthenticateAsync was not expected."))(request));

        public ValueTask<AccessToken> GetTokenAsync(TokenRequestContext context, CancellationToken cancellationToken) =>
            new((owner.OnGetToken ?? throw new InvalidOperationException("GetTokenAsync was not expected."))(request));
    }
}

public sealed class LoginTokenProviderTests
{
    private static (LoginTokenProvider Provider, FakeLoginCredentialFactory Factory, FakeAuthenticationRecordStore Store) Create(
        KnownLogin login,
        AuthenticationRecord? record = null)
    {
        var config = new KustoConfig { Logins = [login] };
        var factory = new FakeLoginCredentialFactory();
        var store = new FakeAuthenticationRecordStore { RecordToReturn = record };
        var provider = new LoginTokenProvider(new InMemoryConfigStore(config), factory, store, LoginTestSupport.CacheName, NullLogger.Instance);
        return (provider, factory, store);
    }

    [Fact]
    public async Task GetTokenAsync_UsesSilentCredentialForTheLoginsTenantAndReusesIt()
    {
        var (provider, factory, _) = Create(LoginTestSupport.Login(tenantId: LoginTestSupport.GuestTenant), LoginTestSupport.Record(LoginTestSupport.GuestTenant));
        factory.OnGetToken = _ => LoginTestSupport.Token(LoginTestSupport.GuestTenant);

        await provider.GetTokenAsync(LoginTestSupport.Cluster(), default);
        await provider.GetTokenAsync(LoginTestSupport.Cluster(), default);

        var request = Assert.Single(factory.Requests);
        Assert.True(request.Silent);
        Assert.Equal(LoginTestSupport.GuestTenant, request.TenantId);
        Assert.Equal(LoginTestSupport.CacheName, request.TokenCacheName);
        Assert.NotNull(request.AuthenticationRecord);
    }

    [Fact]
    public async Task GetTokenAsync_MissingRecord_AsksForAuthLoginWithoutCallingCredential()
    {
        var (provider, factory, _) = Create(LoginTestSupport.Login());

        var exception = await Assert.ThrowsAsync<UserFacingException>(() => provider.GetTokenAsync(LoginTestSupport.Cluster(), default));

        Assert.Contains("kusto auth login work", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("az login", exception.Message, StringComparison.Ordinal);
        Assert.Empty(factory.Requests);
    }

    [Fact]
    public async Task GetTokenAsync_InteractionRequired_AsksForAuthLogin()
    {
        var (provider, factory, _) = Create(LoginTestSupport.Login(), LoginTestSupport.Record());
        factory.OnGetToken = _ => throw new AuthenticationRequiredException("interaction required", new TokenRequestContext(["scope"]));

        var exception = await Assert.ThrowsAsync<UserFacingException>(() => provider.GetTokenAsync(LoginTestSupport.Cluster(), default));

        Assert.Contains("kusto auth login work", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetTokenAsync_TokenFromAnotherTenant_IsRejected()
    {
        var (provider, factory, _) = Create(LoginTestSupport.Login(), LoginTestSupport.Record());
        factory.OnGetToken = _ => LoginTestSupport.Token(LoginTestSupport.GuestTenant);

        await Assert.ThrowsAsync<UserFacingException>(() => provider.GetTokenAsync(LoginTestSupport.Cluster(), default));
    }

    [Fact]
    public async Task GetTokenAsync_ClusterInAnotherCloud_FailsBeforeAcquiringToken()
    {
        var (provider, factory, _) = Create(LoginTestSupport.Login(cloud: LoginClouds.UsGovernment), LoginTestSupport.Record());

        var exception = await Assert.ThrowsAsync<UserFacingException>(() => provider.GetTokenAsync(LoginTestSupport.Cluster(), default));

        Assert.Contains("different cloud", exception.Message, StringComparison.Ordinal);
        Assert.Empty(factory.Requests);
    }

    [Fact]
    public async Task GetTokenAsync_UndefinedLogin_Fails()
    {
        var (provider, _, _) = Create(LoginTestSupport.Login());

        var exception = await Assert.ThrowsAsync<UserFacingException>(() => provider.GetTokenAsync(LoginTestSupport.Cluster("missing"), default));

        Assert.Contains("'missing'", exception.Message, StringComparison.Ordinal);
    }
}

public sealed class LoginAuthenticatorTests
{
    private static LoginAuthenticator Create(FakeLoginCredentialFactory factory, FakeAuthenticationRecordStore store) =>
        new(factory, store, LoginTestSupport.CacheName, TextWriter.Null, NullLogger.Instance);

    [Fact]
    public async Task LoginAsync_HomeTenant_ResolvesTenantAndAccountAndVerifiesSilentReuse()
    {
        var factory = new FakeLoginCredentialFactory
        {
            OnAuthenticate = _ => LoginTestSupport.Record(),
            OnGetToken = request => LoginTestSupport.Token(request.TenantId)
        };
        var store = new FakeAuthenticationRecordStore();

        var login = await Create(factory, store).LoginAsync(new KustoConfig(), "work", new LoginRequest(), default);

        Assert.Equal(LoginTestSupport.HomeTenant, login.TenantId);
        Assert.Equal(LoginTestSupport.Account, login.Account);
        Assert.Equal(LoginConstants.OrganizationsTenant, factory.Requests[0].TenantId);
        Assert.False(factory.Requests[0].Silent);
        Assert.True(factory.Requests[1].Silent);
        Assert.Equal(LoginTestSupport.HomeTenant, factory.Requests[1].TenantId);
        Assert.Equal(1, store.SaveCount);
        Assert.Equal(LoginConstants.ClientId, store.LastSavedKey!.ClientId);
    }

    [Fact]
    public async Task LoginAsync_ReturnedTenantDiffersFromRequested_FailsWithoutSaving()
    {
        var factory = new FakeLoginCredentialFactory { OnAuthenticate = _ => LoginTestSupport.Record(LoginTestSupport.HomeTenant) };
        var store = new FakeAuthenticationRecordStore();

        await Assert.ThrowsAsync<UserFacingException>(() =>
            Create(factory, store).LoginAsync(new KustoConfig(), "guest", new LoginRequest { Tenant = LoginTestSupport.GuestTenant }, default));

        Assert.Equal(0, store.SaveCount);
    }

    [Fact]
    public async Task LoginAsync_ExistingLogin_ReusesSavedTenantAndEnforcesSavedAccount()
    {
        var factory = new FakeLoginCredentialFactory
        {
            OnAuthenticate = _ => LoginTestSupport.Record(LoginTestSupport.GuestTenant, "someone-else@contoso.com")
        };
        var store = new FakeAuthenticationRecordStore();
        var config = new KustoConfig { Logins = [LoginTestSupport.Login("guest", LoginTestSupport.GuestTenant)] };

        var exception = await Assert.ThrowsAsync<UserFacingException>(() =>
            Create(factory, store).LoginAsync(config, "guest", new LoginRequest(), default));

        Assert.Contains("--account", exception.Message, StringComparison.Ordinal);
        Assert.Equal(LoginTestSupport.GuestTenant, factory.Requests[0].TenantId);
        Assert.Equal(LoginTestSupport.Account, factory.Requests[0].LoginHint);
        Assert.Equal(0, store.SaveCount);
    }
}

public sealed class LoginConfigurationTests
{
    private static KustoConfig ConfigWithDefaultLogin() => new()
    {
        Logins = [LoginTestSupport.Login()],
        DefaultLogin = "work",
        Clusters =
        [
            new KnownCluster { Name = "help", Url = "https://help.kusto.windows.net" },
            new KnownCluster
            {
                Name = "cross-tenant",
                Url = WamTestSupport.ClusterUrl,
                Authentication = new ClusterAuthentication
                {
                    Mode = ClusterAuthenticationModes.Wam,
                    TenantId = WamTestSupport.TenantId,
                    Account = WamTestSupport.Account
                }
            }
        ]
    };

    [Theory]
    [InlineData("help")]
    [InlineData("https://unsaved.westus.kusto.windows.net")]
    public void ResolveCluster_WithoutOwnAuthentication_UsesDefaultLogin(string reference)
    {
        var resolved = new KustoConnectionResolver().ResolveCluster(ConfigWithDefaultLogin(), reference);

        Assert.True(ClusterAuthenticationModes.IsLogin(resolved.Authentication));
        Assert.Equal("work", resolved.Authentication.Login);
    }

    [Fact]
    public void ResolveCluster_WamCluster_IgnoresDefaultLogin()
    {
        var resolved = new KustoConnectionResolver().ResolveCluster(ConfigWithDefaultLogin(), "cross-tenant");

        Assert.True(ClusterAuthenticationModes.IsWam(resolved.Authentication));
    }

    [Fact]
    public void ParseForAdd_LoginOptionImpliesLoginMode()
    {
        var authentication = ClusterAuthenticationParser.ParseForAdd(null, null, null, " work ");

        Assert.True(ClusterAuthenticationModes.IsLogin(authentication));
        Assert.Equal("work", authentication!.Login);
    }

    [Theory]
    [InlineData("wam", null)]
    [InlineData(null, "11111111-1111-1111-1111-111111111111")]
    public void ParseForAdd_LoginCombinedWithWamOrTenant_IsRejected(string? mode, string? tenant)
    {
        Assert.Throws<UserFacingException>(() => ClusterAuthenticationParser.ParseForAdd(mode, tenant, null, "work"));
    }

    [Fact]
    public async Task RoutingTokenProvider_LoginCluster_UsesLoginProviderOnly()
    {
        var defaultProvider = new RecordingTokenProvider("default-token");
        var loginProvider = new RecordingTokenProvider("login-token");
        var router = new RoutingTokenProvider(defaultProvider, new RecordingTokenProvider("wam-token"), loginProvider);

        var token = await router.GetTokenAsync(LoginTestSupport.Cluster(), default);

        Assert.Equal("login-token", token);
        Assert.Equal(0, defaultProvider.CallCount);
    }

    [Fact]
    public async Task FileConfigStore_RoundTripsLoginsAndLoginBoundClusters()
    {
        var directory = Path.Combine(Path.GetTempPath(), "kusto-config-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var store = new FileConfigStore(Path.Combine(directory, "config.json"));
            var config = ConfigWithDefaultLogin();
            config.Clusters.Add(new KnownCluster
            {
                Name = "guest",
                Url = "https://guest.kusto.windows.net",
                Authentication = new ClusterAuthentication { Mode = ClusterAuthenticationModes.Login, Login = "work" }
            });
            await store.SaveAsync(config, default);

            var reloaded = await store.LoadAsync(default);

            var login = Assert.Single(reloaded.Logins!);
            Assert.Equal(LoginTestSupport.HomeTenant, login.TenantId);
            Assert.Equal(LoginTestSupport.Account, login.Account);
            Assert.Equal("work", reloaded.DefaultLogin);
            Assert.Equal("work", reloaded.Clusters.Single(cluster => cluster.Name == "guest").Authentication!.Login);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("organizations", "organizations")]
    [InlineData("33333333-3333-3333-3333-333333333333", "33333333-3333-3333-3333-333333333333")]
    [InlineData("Contoso.OnMicrosoft.com", "contoso.onmicrosoft.com")]
    public void NormalizeTenant_AcceptsGuidDomainOrOrganizations(string input, string expected)
    {
        Assert.Equal(expected, LoginProfiles.NormalizeTenant(input));
    }

    [Fact]
    public void NormalizeTenant_RejectsInvalidValue()
    {
        Assert.Throws<UserFacingException>(() => LoginProfiles.NormalizeTenant("not a tenant"));
    }
}
