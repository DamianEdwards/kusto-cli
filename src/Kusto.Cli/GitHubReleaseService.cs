using System.ComponentModel;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using NuGet.Versioning;

namespace Kusto.Cli;

internal sealed class GitHubReleaseService
{
    private static readonly TimeSpan ApiTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan GitHubCliTimeout = TimeSpan.FromSeconds(5);
    private static readonly HttpClient SharedHttpClient = CreateHttpClient();
    private readonly HttpClient _httpClient;
    private readonly ILogger<GitHubReleaseService> _logger;
    private readonly string _repository;
    private readonly string? _localSource;
    private readonly Func<CancellationToken, Task<string?>> _getGitHubCliTokenAsync;
    private string? _gitHubCliToken;
    private bool _resolvedGitHubCliToken;

    public GitHubReleaseService(ILogger<GitHubReleaseService> logger)
        : this(
            logger,
            SharedHttpClient,
            Environment.GetEnvironmentVariable(AppIdentity.UpdateRepositoryEnvVar)
                ?? AppIdentity.DefaultRepository,
            Environment.GetEnvironmentVariable(AppIdentity.UpdateSourceEnvVar))
    {
    }

    internal GitHubReleaseService(
        ILogger<GitHubReleaseService> logger,
        HttpClient httpClient,
        string repository,
        string? localSource,
        Func<CancellationToken, Task<string?>>? getGitHubCliTokenAsync = null)
    {
        _logger = logger;
        _httpClient = httpClient;
        _repository = repository;
        _localSource = localSource;
        _getGitHubCliTokenAsync = getGitHubCliTokenAsync ?? ReadGitHubCliTokenAsync;
    }

    public string Repository => _repository;
    public bool IsLocalSource => !string.IsNullOrWhiteSpace(_localSource);

    public async Task<GitHubRelease?> GetLatestReleaseAsync(
        NuGetVersion currentVersion,
        bool allowPreRelease,
        bool stableOnly,
        CancellationToken cancellationToken)
    {
        if (IsLocalSource)
        {
            return GetLocalRelease(currentVersion, allowPreRelease, stableOnly);
        }

        using var timeoutSource =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(ApiTimeout);
        using var response = await SendUpdateRequestAsync(
            $"https://api.github.com/repos/{_repository}/releases?per_page=100",
            "list releases",
            ApiTimeout,
            timeoutSource.Token,
            cancellationToken);

        await using var stream =
            await response.Content.ReadAsStreamAsync(timeoutSource.Token);
        using var document = await JsonDocument.ParseAsync(
            stream,
            cancellationToken: timeoutSource.Token);
        return SelectLatestRelease(
            document.RootElement,
            currentVersion,
            allowPreRelease,
            stableOnly,
            GetPlatformAssetName());
    }

    internal static GitHubRelease? SelectLatestRelease(
        JsonElement releases,
        NuGetVersion currentVersion,
        bool allowPreRelease,
        bool stableOnly,
        string assetName)
    {
        var candidates = new List<(NuGetVersion Version, GitHubRelease Release)>();

        foreach (var release in releases.EnumerateArray())
        {
            if (release.TryGetProperty("draft", out var draft) && draft.GetBoolean())
            {
                continue;
            }

            var tagName = release.TryGetProperty("tag_name", out var tag)
                ? tag.GetString()
                : null;
            if (!VersionHelper.TryParse(tagName, out var version)
                || tagName!.StartsWith("install-scripts-v", StringComparison.OrdinalIgnoreCase)
                || !ReleaseHasAsset(release, assetName)
                || !VersionHelper.IsUpdateCandidate(currentVersion, version, allowPreRelease, stableOnly))
            {
                continue;
            }

            var isPrerelease = release.TryGetProperty("prerelease", out var prerelease)
                && prerelease.GetBoolean();
            candidates.Add((
                version,
                new GitHubRelease(
                    tagName,
                    version.ToNormalizedString(),
                    isPrerelease,
                    VersionHelper.IsDevBuild(version))));
        }

        return candidates
            .OrderByDescending(candidate => candidate.Version, VersionComparer.VersionRelease)
            .Select(candidate => candidate.Release)
            .FirstOrDefault();
    }

    public async Task DownloadReleaseAssetAsync(
        string tag,
        string assetName,
        string destinationDirectory,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(destinationDirectory);
        var destinationPath = Path.Combine(destinationDirectory, assetName);

        if (IsLocalSource)
        {
            var localPath = Path.Combine(_localSource!, assetName);
            if (!File.Exists(localPath))
            {
                throw new UserFacingException(
                    $"The local update source '{_localSource}' does not contain '{assetName}'.");
            }

            File.Copy(localPath, destinationPath, overwrite: true);
            return;
        }

        var downloadUrl = await GetReleaseAssetDownloadUrlAsync(tag, assetName, cancellationToken);
        using var timeoutSource =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(DownloadTimeout);
        using var response = await SendUpdateRequestAsync(
            downloadUrl,
            $"download '{assetName}'",
            DownloadTimeout,
            timeoutSource.Token,
            cancellationToken);

        await using var source =
            await response.Content.ReadAsStreamAsync(timeoutSource.Token);
        await using var destination = File.Create(destinationPath);
        await source.CopyToAsync(destination, timeoutSource.Token);
    }

    public static string ExtractReleaseArchive(string archivePath, string destinationDirectory)
    {
        Directory.CreateDirectory(destinationDirectory);

        if (archivePath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
        {
            ExtractTarGzipSafely(archivePath, destinationDirectory);
        }
        else
        {
            ZipFile.ExtractToDirectory(archivePath, destinationDirectory, overwriteFiles: true);
        }

        var executablePath = Path.Combine(destinationDirectory, AppIdentity.GetExecutableFileName());
        if (!File.Exists(executablePath))
        {
            throw new UserFacingException(
                $"The update archive did not contain '{AppIdentity.GetExecutableFileName()}'.");
        }

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                executablePath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }

        return executablePath;
    }

    private static void ExtractTarGzipSafely(
        string archivePath,
        string destinationDirectory)
    {
        var root = Path.GetFullPath(destinationDirectory)
            .TrimEnd(Path.DirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        using var archive = File.OpenRead(archivePath);
        using var gzip = new GZipStream(archive, CompressionMode.Decompress);
        using var reader = new TarReader(gzip);

        while (reader.GetNextEntry(copyData: false) is { } entry)
        {
            var name = entry.Name
                .Replace('/', Path.DirectorySeparatorChar)
                .Replace('\\', Path.DirectorySeparatorChar);
            while (name.StartsWith(
                       $".{Path.DirectorySeparatorChar}",
                       StringComparison.Ordinal))
            {
                name = name[2..];
            }
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            if (Path.IsPathRooted(name))
            {
                throw new UserFacingException(
                    $"The update archive contains absolute path '{entry.Name}'.");
            }

            var destinationPath = Path.GetFullPath(
                Path.Combine(destinationDirectory, name));
            if (!destinationPath.StartsWith(root, StringComparison.Ordinal))
            {
                throw new UserFacingException(
                    $"The update archive contains path outside its payload: '{entry.Name}'.");
            }

            switch (entry.EntryType)
            {
                case TarEntryType.Directory:
                    Directory.CreateDirectory(destinationPath);
                    break;
                case TarEntryType.RegularFile:
                case TarEntryType.V7RegularFile:
                case TarEntryType.ContiguousFile:
                    Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
                    entry.ExtractToFile(destinationPath, overwrite: true);
                    break;
                case TarEntryType.ExtendedAttributes:
                case TarEntryType.GlobalExtendedAttributes:
                    break;
                default:
                    throw new UserFacingException(
                        $"The update archive contains unsupported entry '{entry.Name}' ({entry.EntryType}).");
            }
        }
    }

    public static string GetPlatformAssetName()
    {
        var architecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture switch
        {
            System.Runtime.InteropServices.Architecture.X64 => "x64",
            System.Runtime.InteropServices.Architecture.Arm64 => "arm64",
            var value => throw new PlatformNotSupportedException(
                $"Self-update does not support architecture '{value}'.")
        };

        if (OperatingSystem.IsWindows())
        {
            return $"kusto-win-{architecture}.zip";
        }

        if (OperatingSystem.IsMacOS())
        {
            return $"kusto-osx-{architecture}.tar.gz";
        }

        if (OperatingSystem.IsLinux())
        {
            return $"kusto-linux-{architecture}.tar.gz";
        }

        throw new PlatformNotSupportedException("Self-update supports Windows, macOS, and Linux.");
    }

    private GitHubRelease? GetLocalRelease(
        NuGetVersion currentVersion,
        bool allowPreRelease,
        bool stableOnly)
    {
        if (!Directory.Exists(_localSource))
        {
            throw new UserFacingException(
                $"The local update source '{_localSource}' does not exist.");
        }

        var metadataPath = Path.Combine(_localSource, "release-metadata.json");
        if (!File.Exists(metadataPath))
        {
            throw new UserFacingException(
                $"The local update source '{_localSource}' does not contain release-metadata.json.");
        }

        using var document = JsonDocument.Parse(File.ReadAllText(metadataPath));
        var versionText = document.RootElement.TryGetProperty("version", out var versionElement)
            ? versionElement.GetString()
            : null;
        if (!VersionHelper.TryParse(versionText, out var version))
        {
            throw new UserFacingException(
                $"The local update source reported invalid version '{versionText}'.");
        }

        if (!VersionHelper.IsUpdateCandidate(currentVersion, version, allowPreRelease, stableOnly))
        {
            return null;
        }

        return new GitHubRelease(
            version.ToNormalizedString(),
            version.ToNormalizedString(),
            version.IsPrerelease,
            VersionHelper.IsDevBuild(version));
    }

    private async Task<string> GetReleaseAssetDownloadUrlAsync(
        string tag,
        string assetName,
        CancellationToken cancellationToken)
    {
        using var timeoutSource =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(ApiTimeout);
        using var response = await SendUpdateRequestAsync(
            $"https://api.github.com/repos/{_repository}/releases/tags/{Uri.EscapeDataString(tag)}",
            $"read release '{tag}'",
            ApiTimeout,
            timeoutSource.Token,
            cancellationToken);

        await using var stream =
            await response.Content.ReadAsStreamAsync(timeoutSource.Token);
        using var document = await JsonDocument.ParseAsync(
            stream,
            cancellationToken: timeoutSource.Token);
        if (document.RootElement.TryGetProperty("assets", out var assets))
        {
            foreach (var asset in assets.EnumerateArray())
            {
                if (asset.TryGetProperty("name", out var name)
                    && string.Equals(name.GetString(), assetName, StringComparison.OrdinalIgnoreCase)
                    && asset.TryGetProperty("browser_download_url", out var downloadUrl)
                    && downloadUrl.GetString() is { Length: > 0 } value)
                {
                    return value;
                }
            }
        }

        throw new UserFacingException(
            $"Release '{tag}' does not contain the expected asset '{assetName}'.");
    }

    private async Task<HttpResponseMessage> SendUpdateRequestAsync(
        string url,
        string operation,
        TimeSpan timeout,
        CancellationToken timeoutToken,
        CancellationToken callerToken)
    {
        callerToken.ThrowIfCancellationRequested();
        var uri = new Uri(url);
        var isGitHub = IsGitHubOrigin(uri);
        var token = isGitHub ? GetEnvironmentToken() : null;
        var useSavedLogin = isGitHub && uri.Host == "api.github.com" && token is null;
        if (useSavedLogin)
        {
            token = await GetGitHubCliTokenAsync(callerToken);
        }

        using var request = CreateRequest(uri, token);
        var response = await SendAsync(request, timeout, timeoutToken, callerToken);
        if (useSavedLogin && response.StatusCode == HttpStatusCode.Unauthorized
            && (response.RequestMessage ?? request).Headers.Authorization is not null)
        {
            response.Dispose();
            _gitHubCliToken = null;
            _logger.LogDebug("GitHub rejected the saved CLI credential; retrying the update request anonymously.");
            using var retry = CreateRequest(uri, token: null);
            response = await SendAsync(retry, timeout, timeoutToken, callerToken);
            return EnsureSuccess(operation, retry, response);
        }

        return EnsureSuccess(operation, request, response);
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        TimeSpan timeout,
        CancellationToken timeoutToken,
        CancellationToken callerToken)
    {
        try
        {
            return await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                timeoutToken);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            throw new UserFacingException(
                $"GitHub did not respond within {timeout.TotalSeconds:0} seconds.");
        }
        catch (HttpRequestException ex)
        {
            throw new UserFacingException(
                "The update request to GitHub failed. Check network connectivity and retry.",
                ex);
        }
    }

    private static HttpRequestMessage CreateRequest(Uri uri, string? token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.UserAgent.Add(
            new ProductInfoHeaderValue(AppIdentity.CommandName, VersionHelper.GetCurrentVersion() ?? "0.0.0"));

        if (!string.IsNullOrWhiteSpace(token))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return request;
    }

    private static bool IsGitHubOrigin(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.Host is "api.github.com" or "github.com";

    private static string? GetEnvironmentToken()
    {
        var token = Environment.GetEnvironmentVariable("GITHUB_TOKEN");
        if (string.IsNullOrWhiteSpace(token))
        {
            token = Environment.GetEnvironmentVariable("GH_TOKEN");
        }

        return string.IsNullOrWhiteSpace(token) ? null : token;
    }

    private async Task<string?> GetGitHubCliTokenAsync(CancellationToken cancellationToken)
    {
        if (!_resolvedGitHubCliToken)
        {
            _gitHubCliToken = await _getGitHubCliTokenAsync(cancellationToken);
            _resolvedGitHubCliToken = true;
        }

        return _gitHubCliToken;
    }

    private async Task<string?> ReadGitHubCliTokenAsync(CancellationToken cancellationToken)
    {
        var ghPath = FindGitHubCliOnPath();
        if (ghPath is null)
        {
            _logger.LogDebug("GitHub CLI was not found on PATH; checking for updates anonymously.");
            return null;
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = ghPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            ArgumentList = { "auth", "token", "--hostname", "github.com" }
        };
        startInfo.Environment["GH_PROMPT_DISABLED"] = "1";

        try
        {
            using var process = Process.Start(startInfo);
            if (process is null)
            {
                _logger.LogDebug("GitHub CLI did not start; checking for updates anonymously.");
                return null;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(GitHubCliTimeout);
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);

            try
            {
                await Task.WhenAll(stdout, stderr, process.WaitForExitAsync(timeout.Token))
                    .WaitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill();
                    }
                }
                catch (InvalidOperationException) when (process.HasExited)
                {
                    // The process exited before it could be killed.
                }
                catch (Win32Exception ex)
                {
                    _logger.LogDebug("Could not stop GitHub CLI (error {ErrorCode}).", ex.NativeErrorCode);
                }

                cancellationToken.ThrowIfCancellationRequested();
                _logger.LogDebug("GitHub CLI credential lookup timed out; checking for updates anonymously.");
                return null;
            }

            var token = (await stdout).Trim();
            if (process.ExitCode == 0 && token.Length > 0 && !token.Any(char.IsWhiteSpace))
            {
                _logger.LogDebug("Using GitHub CLI credentials for the update.");
                return token;
            }

            _logger.LogDebug("GitHub CLI did not return a credential; checking for updates anonymously.");
        }
        catch (Exception ex) when (ex is Win32Exception or IOException)
        {
            _logger.LogDebug("GitHub CLI credential lookup failed; checking for updates anonymously.");
        }

        return null;
    }

    private static string? FindGitHubCliOnPath()
    {
        // Resolve an absolute path so process startup can't implicitly search the working directory.
        var executable = OperatingSystem.IsWindows() ? "gh.exe" : "gh";
        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var entry in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var directory = OperatingSystem.IsWindows() ? entry.Trim('"') : entry;
            if (!Path.IsPathFullyQualified(directory))
            {
                continue;
            }

            var candidate = Path.Combine(directory, executable);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static HttpResponseMessage EnsureSuccess(
        string operation,
        HttpRequestMessage request,
        HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode)
        {
            return response;
        }

        using (response)
        {
            var actualRequest = response.RequestMessage ?? request;
            var guidance = string.Empty;
            if (actualRequest.RequestUri is { } uri && IsGitHubOrigin(uri))
            {
                var rateLimited = response.StatusCode == HttpStatusCode.TooManyRequests
                    || (response.StatusCode == HttpStatusCode.Forbidden
                        && response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining)
                        && remaining.Contains("0"));
                if (rateLimited)
                {
                    guidance = actualRequest.Headers.Authorization is null
                        ? " The anonymous API rate limit was exceeded. Sign in with 'gh auth login --hostname github.com' or set GITHUB_TOKEN or GH_TOKEN."
                        : " The GitHub API rate limit was exceeded. Wait and try again.";
                }
                else if (response.StatusCode == HttpStatusCode.Unauthorized && actualRequest.Headers.Authorization is not null)
                {
                    guidance = " GitHub rejected the configured credential. Check GITHUB_TOKEN or GH_TOKEN.";
                }
            }

            throw new UserFacingException($"GitHub could not {operation}.{guidance}");
        }
    }

    private static bool ReleaseHasAsset(JsonElement release, string assetName)
    {
        if (!release.TryGetProperty("assets", out var assets))
        {
            return false;
        }

        foreach (var asset in assets.EnumerateArray())
        {
            if (asset.TryGetProperty("name", out var name)
                && string.Equals(name.GetString(), assetName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient();
        client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        return client;
    }
}
