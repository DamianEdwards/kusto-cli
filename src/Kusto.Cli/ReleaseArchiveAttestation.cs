using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Sigstore;

namespace Kusto.Cli;

internal static class ReleaseArchiveAttestation
{
    internal const string Workflow = "release.yml";

    public static async Task VerifyAsync(
        string archivePath,
        string repository,
        string sourceRef,
        string bundlePath,
        CancellationToken cancellationToken)
    {
        var parts = repository.Split('/');
        if (parts.Length != 2 || parts.Any(string.IsNullOrWhiteSpace))
        {
            throw new InvalidDataException($"Release repository '{repository}' must use owner/name format.");
        }

        if (!File.Exists(bundlePath))
        {
            throw new InvalidDataException("The release does not contain its portable Sigstore attestation bundle.");
        }

        var policy = new VerificationPolicy
        {
            CertificateIdentity = new CertificateIdentity
            {
                Issuer = "https://token.actions.githubusercontent.com",
                SubjectAlternativeNamePattern =
                    $"\\Ahttps://github\\.com/{Regex.Escape(repository)}/\\.github/workflows/{Regex.Escape(Workflow)}@{Regex.Escape(sourceRef)}\\z",
                Extensions = new CertificateExtensionPolicy
                {
                    SourceRepositoryUri = $"https://github.com/{repository}",
                    SourceRepositoryRef = sourceRef
                }
            }
        };

        string[] bundleLines;
        try
        {
            bundleLines = await File.ReadAllLinesAsync(bundlePath, cancellationToken);
        }
        catch (IOException ex)
        {
            throw new InvalidDataException("The release Sigstore attestation bundle could not be read.", ex);
        }

        var verifier = new SigstoreVerifier();
        await using var artifactStream = File.OpenRead(archivePath);
        var archiveDigest = Convert.ToHexString(await SHA256.HashDataAsync(artifactStream, cancellationToken));
        string? failure = null;
        foreach (var bundleJson in bundleLines)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(bundleJson))
            {
                continue;
            }

            try
            {
                var bundle = SigstoreBundle.Deserialize(bundleJson);
                artifactStream.Position = 0;
                var (success, result) = await verifier.TryVerifyStreamAsync(artifactStream, bundle, policy);
                if (success)
                {
                    if (HasMatchingSlsaSubject(bundleJson, archiveDigest))
                    {
                        return;
                    }

                    failure = "The verified attestation did not contain signed SLSA v1 provenance for this archive's SHA256 digest.";
                }
                else if (!string.IsNullOrWhiteSpace(result?.FailureReason))
                {
                    failure = result.FailureReason;
                }
            }
            catch (Exception ex) when (ex is JsonException or FormatException)
            {
                failure = ex.Message;
            }
        }

        var detail = failure is null ? string.Empty : $" Last verifier error: {failure}";
        throw new InvalidDataException(
            $"GitHub provenance for '{Path.GetFileName(archivePath)}' did not match {repository}/.github/workflows/{Workflow}@{sourceRef}.{detail}");
    }

    internal static bool HasMatchingSlsaSubject(string bundleJson, string archiveDigest)
    {
        using var bundle = JsonDocument.Parse(bundleJson);
        if (bundle.RootElement.ValueKind != JsonValueKind.Object
            || !bundle.RootElement.TryGetProperty("dsseEnvelope", out var envelope)
            || envelope.ValueKind != JsonValueKind.Object
            || !envelope.TryGetProperty("payload", out var payload)
            || payload.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        using var statement = JsonDocument.Parse(payload.GetBytesFromBase64());
        return statement.RootElement.ValueKind == JsonValueKind.Object
            && statement.RootElement.TryGetProperty("_type", out var type)
            && type.ValueKind == JsonValueKind.String
            && type.ValueEquals("https://in-toto.io/Statement/v1")
            && statement.RootElement.TryGetProperty("predicateType", out var predicate)
            && predicate.ValueKind == JsonValueKind.String
            && predicate.ValueEquals("https://slsa.dev/provenance/v1")
            && statement.RootElement.TryGetProperty("subject", out var subjects)
            && subjects.ValueKind == JsonValueKind.Array
            && subjects.EnumerateArray().Any(subject =>
                subject.ValueKind == JsonValueKind.Object
                && subject.TryGetProperty("digest", out var digest)
                && digest.ValueKind == JsonValueKind.Object
                && digest.TryGetProperty("sha256", out var sha256)
                && sha256.ValueKind == JsonValueKind.String
                && string.Equals(sha256.GetString(), archiveDigest, StringComparison.OrdinalIgnoreCase));
    }
}
