using System.Text.Json;
using System.Text.RegularExpressions;
using Azure.Core;
using Microsoft.Extensions.Logging;

namespace Kusto.Cli;

internal sealed class TelemetryClassificationState
{
    public bool MicrosoftInternal { get; set; }

    public DateTimeOffset ObservedAt { get; set; }
}

/// <summary>
/// Classifies whether the identity used with the CLI belongs to the Microsoft corporate tenant, from the
/// <c>tid</c>/<c>idp</c> claims of access tokens the CLI already acquires. Only the resulting boolean and
/// when it was observed are stored, in <c>&lt;app home&gt;/telemetry/classification</c>; tokens, tenant IDs,
/// and other claims are never stored or logged. Failures are swallowed and never affect token acquisition.
/// </summary>
internal sealed partial class TelemetryAccountClassifier(string path, TimeProvider clock, ILogger logger)
{
    internal const string MicrosoftTenantId = "72f988bf-86f1-41af-91ab-2d7cd011db47";

    /// <summary>How long a Microsoft-identity observation outranks later non-Microsoft ones.</summary>
    internal static readonly TimeSpan InternalRetention = TimeSpan.FromDays(30);

    /// <summary>How often an unchanged observation is rewritten to refresh its timestamp.</summary>
    internal static readonly TimeSpan RefreshInterval = TimeSpan.FromDays(1);

    private readonly object _sync = new();
    private bool? _observedThisProcess;

    public string Path { get; } = path;

    public void Observe(string accessToken)
    {
        try
        {
            if (Classify(accessToken) is not { } isInternal)
            {
                return;
            }

            lock (_sync)
            {
                if (_observedThisProcess == isInternal)
                {
                    return;
                }

                _observedThisProcess = isInternal;
                Update(isInternal);
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not classify the signed-in account for telemetry.");
        }
    }

    /// <summary>The cached classification, or null when no identity has been observed.</summary>
    public bool? Read() => TryReadState()?.MicrosoftInternal;

    /// <summary>
    /// True when the token's home tenant is the Microsoft corporate tenant: the tenant in <c>idp</c> for guest
    /// accounts, otherwise <c>tid</c>. Null when the token can't be read.
    /// </summary>
    internal static bool? Classify(string accessToken)
    {
        if (!JwtTokenClaims.TryReadIdentityClaims(accessToken, out var tenantId, out var identityProvider))
        {
            return null;
        }

        string? homeTenant;
        if (!string.IsNullOrWhiteSpace(identityProvider))
        {
            var match = EntraIdentityProviderPattern().Match(identityProvider);
            if (!match.Success)
            {
                // Personal Microsoft accounts and external identity providers aren't corporate identities.
                return false;
            }

            homeTenant = match.Groups["tenant"].Value;
        }
        else
        {
            homeTenant = tenantId;
        }

        return string.IsNullOrWhiteSpace(homeTenant)
            ? null
            : string.Equals(homeTenant, MicrosoftTenantId, StringComparison.OrdinalIgnoreCase);
    }

    private void Update(bool isInternal)
    {
        var now = clock.GetUtcNow();
        if (TryReadState() is { } current && current.ObservedAt <= now)
        {
            var age = now - current.ObservedAt;
            if (current.MicrosoftInternal == isInternal && age < RefreshInterval)
            {
                return;
            }

            if (current.MicrosoftInternal && !isInternal && age < InternalRetention)
            {
                return;
            }
        }

        var state = new TelemetryClassificationState { MicrosoftInternal = isInternal, ObservedAt = now };
        TelemetryFiles.TryWriteAtomically(
            Path,
            JsonSerializer.Serialize(state, KustoJsonSerializerContext.Default.TelemetryClassificationState),
            logger);
    }

    private TelemetryClassificationState? TryReadState()
    {
        if (!TelemetryFiles.TryReadAllText(Path, logger, out var text))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(text, KustoJsonSerializerContext.Default.TelemetryClassificationState);
        }
        catch (JsonException ex)
        {
            logger.LogDebug(ex, "Could not read the telemetry account classification.");
            return null;
        }
    }

    [GeneratedRegex(@"^https://sts\.windows\.net/(?<tenant>[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})/?$")]
    private static partial Regex EntraIdentityProviderPattern();
}

/// <summary>Feeds tokens acquired for Kusto requests to the telemetry account classifier.</summary>
internal sealed class ClassifyingTokenProvider(ITokenProvider inner, TelemetryAccountClassifier classifier) : ITokenProvider
{
    public async Task<string> GetTokenAsync(ResolvedCluster cluster, CancellationToken cancellationToken)
    {
        var token = await inner.GetTokenAsync(cluster, cancellationToken);
        classifier.Observe(token);
        return token;
    }
}

/// <summary>Feeds tokens acquired by an Azure credential (for example the dashboards' Azure CLI credential) to the classifier.</summary>
internal sealed class ClassifyingTokenCredential(TokenCredential inner, TelemetryAccountClassifier classifier) : TokenCredential
{
    public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
    {
        var token = inner.GetToken(requestContext, cancellationToken);
        classifier.Observe(token.Token);
        return token;
    }

    public override async ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
    {
        var token = await inner.GetTokenAsync(requestContext, cancellationToken);
        classifier.Observe(token.Token);
        return token;
    }
}
