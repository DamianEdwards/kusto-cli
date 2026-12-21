using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using NuGet.Versioning;

namespace Kusto.Cli.Tests;

[Collection("Console")]
public sealed class GitHubReleaseServiceTests
{
    [Theory]
    [InlineData("github-env", "gh-env", "github-env", 0)]
    [InlineData(" ", "gh-env", "gh-env", 0)]
    [InlineData(null, null, "saved-login", 1)]
    public async Task GetLatestRelease_UsesEnvironmentTokensBeforeGitHubCli(
        string? githubToken, string? ghToken, string expected, int expectedLookups)
    {
        using var environment = new TokenEnvironment(githubToken, ghToken);
        using var client = new HttpClient(new StubHandler(request =>
        {
            Assert.Equal("api.github.com", request.RequestUri!.Host);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal(expected, request.Headers.Authorization?.Parameter);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") };
        }));

        var lookups = 0;
        var service = CreateService(client, _ =>
        {
            lookups++;
            return Task.FromResult<string?>("saved-login");
        });

        await CheckForReleaseAsync(service);
        Assert.Equal(expectedLookups, lookups);
    }

    [Theory]
    [InlineData(null, "Sign in with 'gh auth login --hostname github.com'")]
    [InlineData("saved-login", "Wait and try again.")]
    public async Task GetLatestRelease_GivesRateLimitGuidanceForTheCredentialUsed(
        string? savedToken, string guidance)
    {
        using var environment = new TokenEnvironment();
        using var client = new HttpClient(new StubHandler(request =>
        {
            Assert.Equal(savedToken, request.Headers.Authorization?.Parameter);
            var response = new HttpResponseMessage(HttpStatusCode.Forbidden);
            response.Headers.Add("X-RateLimit-Remaining", "0");
            return response;
        }));
        var service = CreateService(client, _ => Task.FromResult(savedToken));

        var ex = await Assert.ThrowsAsync<UserFacingException>(() => CheckForReleaseAsync(service));
        Assert.Contains(guidance, ex.Message);
    }

    [Fact]
    public async Task GetLatestRelease_RetriesAnonymouslyAfterSavedLoginIsRejected()
    {
        using var environment = new TokenEnvironment();
        var credentials = new List<string?>();
        using var client = new HttpClient(new StubHandler(request =>
        {
            var token = request.Headers.Authorization?.Parameter;
            credentials.Add(token);
            return token is null
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") }
                : new HttpResponseMessage(HttpStatusCode.Unauthorized);
        }));
        var service = CreateService(client, _ => Task.FromResult<string?>("saved-login"));

        await CheckForReleaseAsync(service);
        await CheckForReleaseAsync(service);

        Assert.Equal(["saved-login", null, null], credentials);
    }

    [Fact]
    public async Task GetLatestRelease_DoesNotRetryWhenAnExplicitTokenIsRejected()
    {
        using var environment = new TokenEnvironment(ghToken: "explicit-token");
        var requests = 0;
        using var client = new HttpClient(new StubHandler(request =>
        {
            requests++;
            Assert.Equal("explicit-token", request.Headers.Authorization?.Parameter);
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        }));
        var service = CreateService(client, _ => throw new InvalidOperationException("Should not look up the saved login."));

        var ex = await Assert.ThrowsAsync<UserFacingException>(() => CheckForReleaseAsync(service));

        Assert.Equal(1, requests);
        Assert.Contains("Check GITHUB_TOKEN or GH_TOKEN", ex.Message);
    }

    [Theory]
    [InlineData("https://api.github.com/repos/owner/repo/releases/assets/123", null, "saved-login")]
    [InlineData("https://github.com/owner/repo/releases/download/v2.0.0/checksums.txt", null, null)]
    [InlineData("https://github.com/owner/repo/releases/download/v2.0.0/checksums.txt", "explicit-token", "explicit-token")]
    [InlineData("https://github.com.example.com/download", "explicit-token", null)]
    [InlineData("http://github.com/download", "explicit-token", null)]
    [InlineData("https://github.com:8443/download", "explicit-token", null)]
    public async Task DownloadReleaseAsset_ScopesCredentialsToGitHub(string url, string? explicitToken, string? assetToken)
    {
        using var environment = new TokenEnvironment(ghToken: explicitToken);
        using var client = new HttpClient(new StubHandler(request =>
        {
            var isAssetRequest = request.RequestUri == new Uri(url);
            Assert.Equal(isAssetRequest ? assetToken : explicitToken ?? "saved-login",
                request.Headers.Authorization?.Parameter);
            var content = isAssetRequest
                ? "checksums content"
                : $$"""{"assets":[{"name":"checksums.txt","browser_download_url":"{{url}}"}]}""";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(content) };
        }));
        var lookups = 0;
        var service = CreateService(client, _ =>
        {
            lookups++;
            return Task.FromResult<string?>("saved-login");
        });

        var destination = Directory.CreateTempSubdirectory("kusto-download-test-");
        try
        {
            await service.DownloadReleaseAssetAsync("v2.0.0", "checksums.txt", destination.FullName, CancellationToken.None);
            Assert.Equal("checksums content", File.ReadAllText(Path.Combine(destination.FullName, "checksums.txt")));
            Assert.Equal(explicitToken is null ? 1 : 0, lookups);
        }
        finally
        {
            destination.Delete(recursive: true);
        }
    }

    [Fact]
    public void SelectLatestRelease_UsesSemVerInsteadOfApiOrder()
    {
        using var releases = JsonDocument.Parse("""
            [
              {
                "tag_name": "v1.1.0",
                "draft": false,
                "prerelease": false,
                "assets": [{ "name": "kusto-win-x64.zip" }]
              },
              {
                "tag_name": "v1.10.0",
                "draft": false,
                "prerelease": false,
                "assets": [{ "name": "kusto-win-x64.zip" }]
              },
              {
                "tag_name": "v1.2.0",
                "draft": false,
                "prerelease": false,
                "assets": [{ "name": "kusto-win-x64.zip" }]
              }
            ]
            """);

        var selected = GitHubReleaseService.SelectLatestRelease(
            releases.RootElement,
            NuGetVersion.Parse("1.0.0"),
            allowPreRelease: false,
            stableOnly: false,
            "kusto-win-x64.zip");

        Assert.NotNull(selected);
        Assert.Equal("v1.10.0", selected.TagName);
    }

    [Fact]
    public void SelectLatestRelease_PreReleaseCanSelectStable()
    {
        using var releases = JsonDocument.Parse("""
            [
              {
                "tag_name": "v1.1.0-pre.2.rel",
                "draft": false,
                "prerelease": true,
                "assets": [{ "name": "kusto-linux-x64.tar.gz" }]
              },
              {
                "tag_name": "v1.1.0",
                "draft": false,
                "prerelease": false,
                "assets": [{ "name": "kusto-linux-x64.tar.gz" }]
              }
            ]
            """);

        var selected = GitHubReleaseService.SelectLatestRelease(
            releases.RootElement,
            NuGetVersion.Parse("1.1.0-pre.1.rel"),
            allowPreRelease: false,
            stableOnly: false,
            "kusto-linux-x64.tar.gz");

        Assert.NotNull(selected);
        Assert.Equal("v1.1.0", selected.TagName);
    }

    [Fact]
    public void SelectLatestRelease_IgnoresDraftsSnapshotsAndMissingAssets()
    {
        using var releases = JsonDocument.Parse("""
            [
              {
                "tag_name": "v9.0.0",
                "draft": true,
                "prerelease": false,
                "assets": [{ "name": "kusto-osx-arm64.tar.gz" }]
              },
              {
                "tag_name": "install-scripts-v2026.08.31.1",
                "draft": false,
                "prerelease": false,
                "assets": [{ "name": "kusto-osx-arm64.tar.gz" }]
              },
              {
                "tag_name": "v2.0.0",
                "draft": false,
                "prerelease": false,
                "assets": [{ "name": "kusto-win-x64.zip" }]
              }
            ]
            """);

        var selected = GitHubReleaseService.SelectLatestRelease(
            releases.RootElement,
            NuGetVersion.Parse("1.0.0"),
            allowPreRelease: false,
            stableOnly: false,
            "kusto-osx-arm64.tar.gz");

        Assert.Null(selected);
    }

    [Fact]
    public void ExtractReleaseArchive_RejectsTarPathTraversal()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            $"kusto-tar-test-{Guid.NewGuid():N}");
        var archivePath = Path.Combine(root, "payload.tar.gz");
        var destination = Path.Combine(root, "extract");
        var outsidePath = Path.Combine(root, "outside.txt");
        Directory.CreateDirectory(root);

        try
        {
            using (var archive = File.Create(archivePath))
            using (var gzip = new GZipStream(archive, CompressionMode.Compress))
            using (var writer = new TarWriter(gzip))
            {
                var bytes = Encoding.UTF8.GetBytes("unexpected");
                writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "../outside.txt")
                {
                    DataStream = new MemoryStream(bytes)
                });
            }

            var exception = Assert.Throws<UserFacingException>(
                () => GitHubReleaseService.ExtractReleaseArchive(
                    archivePath,
                    destination));

            Assert.Contains("outside", exception.Message, StringComparison.OrdinalIgnoreCase);
            Assert.False(File.Exists(outsidePath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static GitHubReleaseService CreateService(HttpClient client, Func<CancellationToken, Task<string?>> getToken) =>
        new(NullLogger<GitHubReleaseService>.Instance, client, "owner/repo", localSource: null, getToken);

    private static Task<GitHubRelease?> CheckForReleaseAsync(GitHubReleaseService service) =>
        service.GetLatestReleaseAsync(NuGetVersion.Parse("1.0.0"), allowPreRelease: false, stableOnly: true, CancellationToken.None);

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class TokenEnvironment : IDisposable
    {
        private readonly string? _githubToken = Environment.GetEnvironmentVariable("GITHUB_TOKEN");
        private readonly string? _ghToken = Environment.GetEnvironmentVariable("GH_TOKEN");

        public TokenEnvironment(string? githubToken = null, string? ghToken = null)
        {
            Environment.SetEnvironmentVariable("GITHUB_TOKEN", githubToken);
            Environment.SetEnvironmentVariable("GH_TOKEN", ghToken);
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("GITHUB_TOKEN", _githubToken);
            Environment.SetEnvironmentVariable("GH_TOKEN", _ghToken);
        }
    }
}
