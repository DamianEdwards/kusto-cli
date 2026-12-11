using System.Security.Cryptography;

namespace Kusto.Cli.Tests;

public sealed class ProvenanceVerifierTests
{
    [Fact]
    public void VerifyChecksum_AcceptsMatchingHash()
    {
        using var fixture = new ProvenanceFixture();

        ProvenanceVerifier.VerifyChecksum(
            fixture.ArchivePath,
            fixture.ChecksumsPath,
            fixture.AssetName);
    }

    [Fact]
    public void VerifyChecksum_RejectsMismatch()
    {
        using var fixture = new ProvenanceFixture();
        File.WriteAllText(
            fixture.ChecksumsPath,
            $"{new string('0', 64)}  {fixture.AssetName}");

        var exception = Assert.Throws<UserFacingException>(
            () => ProvenanceVerifier.VerifyChecksum(
                fixture.ArchivePath,
                fixture.ChecksumsPath,
                fixture.AssetName));

        Assert.Contains("SHA256", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateReleaseMetadata_RejectsDifferentHash()
    {
        using var fixture = new ProvenanceFixture();
        var metadataPath = Path.Combine(fixture.Root, "release-metadata.json");
        File.WriteAllText(metadataPath, $$"""
            {
              "version": "1.2.3",
              "assets": [
                {
                  "name": "{{fixture.AssetName}}",
                  "sha256": "{{new string('0', 64)}}"
                }
              ]
            }
            """);

        var exception = Assert.Throws<UserFacingException>(
            () => ProvenanceVerifier.ValidateReleaseMetadata(
                metadataPath,
                fixture.AssetName,
                fixture.Hash,
                "1.2.3"));

        Assert.Contains("does not agree", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void GetExpectedSha256_RejectsMalformedEntry()
    {
        using var fixture = new ProvenanceFixture();
        File.WriteAllText(fixture.ChecksumsPath, $"not-a-hash  {fixture.AssetName}");

        var exception = Assert.Throws<UserFacingException>(
            () => ProvenanceVerifier.GetExpectedSha256(
                fixture.ChecksumsPath,
                fixture.AssetName));

        Assert.Contains("valid SHA256", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void GetWindowsPowerShellModulePath_UsesWindowsPowerShellLocations()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var paths = ProvenanceVerifier.GetWindowsPowerShellModulePath()
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);

        Assert.Contains(
            paths,
            path => path.EndsWith(
                @"WindowsPowerShell\v1.0\Modules",
                StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(
            paths,
            path => path.Contains(
                @"PowerShell\7\Modules",
                StringComparison.OrdinalIgnoreCase));
        Assert.Equal(
            paths.Length,
            paths.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void GetWindowsExecutablePayloadFileNames_SelectsEveryExeAndDll()
    {
        var files = ProvenanceVerifier.GetWindowsExecutablePayloadFileNames(
        [
            "kusto.exe",
            "libSkiaSharp.dll",
            "native/msalruntime.DLL",
            "LICENSE",
            "THIRD-PARTY-NOTICES.MD",
            "data/settings.json"
        ]);

        Assert.Equal(
        [
            "kusto.exe",
            "libSkiaSharp.dll",
            "native/msalruntime.DLL"
        ], files);
    }

    [Theory]
    [InlineData("kusto.cmd")]
    [InlineData("data/unknown.dat")]
    public void GetWindowsExecutablePayloadFileNames_RejectsUnsupportedFile(string path)
    {
        var error = Assert.Throws<UserFacingException>(() =>
            ProvenanceVerifier.GetWindowsExecutablePayloadFileNames(["kusto.exe", path]));

        Assert.Contains(path, error.Message);
    }

    [Theory]
    [InlineData("https://slsa.dev/provenance/v1", true, true)]
    [InlineData("https://slsa.dev/provenance/v1", false, false)]
    [InlineData("https://example.com/other-predicate", true, false)]
    public void HasMatchingSlsaSubject_RequiresArchiveDigestInSlsaProvenance(
        string predicate, bool matchingSubject, bool expected)
    {
        var digest = new string('A', 64);
        var subjectDigest = matchingSubject ? digest.ToLowerInvariant() : new string('b', 64);
        var statement = $$$"""
            {"_type":"https://in-toto.io/Statement/v1","predicateType":"{{{predicate}}}",
             "subject":[{"digest":{"sha256":"{{{subjectDigest}}}"}}]}
            """;
        var payload = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(statement));
        var bundle = $$$"""{"dsseEnvelope":{"payload":"{{{payload}}}"}}""";

        Assert.Equal(expected, ReleaseArchiveAttestation.HasMatchingSlsaSubject(bundle, digest));
    }

    private sealed class ProvenanceFixture : IDisposable
    {
        public ProvenanceFixture()
        {
            Root = Path.Combine(
                Path.GetTempPath(),
                $"kusto-provenance-test-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Root);
            AssetName = "kusto-test.zip";
            ArchivePath = Path.Combine(Root, AssetName);
            ChecksumsPath = Path.Combine(Root, "checksums.txt");
            File.WriteAllText(ArchivePath, "trusted archive bytes");
            Hash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(ArchivePath)));
            File.WriteAllText(ChecksumsPath, $"{Hash}  {AssetName}");
        }

        public string Root { get; }
        public string AssetName { get; }
        public string ArchivePath { get; }
        public string ChecksumsPath { get; }
        public string Hash { get; }

        public void Dispose()
        {
            Directory.Delete(Root, recursive: true);
        }
    }
}
