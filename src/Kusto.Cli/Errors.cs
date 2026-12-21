using Azure.Identity;

namespace Kusto.Cli;

public sealed class UserFacingException(string message, Exception? innerException = null) : Exception(message, innerException)
{
}

/// <summary>
/// Inner exception of a <see cref="UserFacingException"/> for a failed Kusto request, carrying the HTTP status and
/// Kusto's error code (for example <c>BadRequest_EntityNotFound</c>) so callers can react to specific failures.
/// </summary>
public sealed class KustoServiceErrorException(int statusCode, string? errorCode)
    : Exception($"Kusto returned HTTP {statusCode}{(errorCode is null ? string.Empty : $" ({errorCode})")}.")
{
    public const string EntityNotFound = "BadRequest_EntityNotFound";

    public int StatusCode { get; } = statusCode;

    public string? ErrorCode { get; } = errorCode;

    public static bool IsEntityNotFound(Exception exception)
        => exception is UserFacingException { InnerException: KustoServiceErrorException inner } &&
            string.Equals(inner.ErrorCode, EntityNotFound, StringComparison.OrdinalIgnoreCase);
}

public static class ErrorMapper
{
    public static string Map(Exception exception)
    {
        return exception switch
        {
            UserFacingException userFacingException => userFacingException.Message,
            AuthenticationRequiredException => "Interactive sign-in is required. Run 'kusto cluster login <cluster>' to sign in to this cluster.",
            CredentialUnavailableException => DefaultAuthenticationGuidance.CredentialUnavailable,
            AuthenticationFailedException => DefaultAuthenticationGuidance.AuthenticationFailed,
            HttpRequestException => "The request to Kusto failed. Verify the cluster URL and your network connectivity.",
            TaskCanceledException => KustoTimeouts.CreateTimeoutMessage(null),
            _ => "The command failed unexpectedly. Check the log file for details."
        };
    }

    /// <summary>
    /// Maps a command failure to a fixed usage-telemetry outcome category from <see cref="CommandOutcomes"/>,
    /// aligned with <see cref="Map"/>. Only exception types are inspected, never messages.
    /// </summary>
    public static string Categorize(Exception exception, bool cancellationRequested)
    {
        if (cancellationRequested && exception is OperationCanceledException)
        {
            return CommandOutcomes.Cancelled;
        }

        return exception switch
        {
            UserFacingException { InnerException: KustoServiceErrorException } => CommandOutcomes.ServiceError,
            UserFacingException { InnerException: OperationCanceledException or TimeoutException } => CommandOutcomes.Timeout,
            UserFacingException { InnerException: AuthenticationFailedException } => CommandOutcomes.AuthError,
            UserFacingException { InnerException: HttpRequestException } => CommandOutcomes.NetworkError,
            UserFacingException => CommandOutcomes.UserError,
            AuthenticationFailedException => CommandOutcomes.AuthError,
            HttpRequestException => CommandOutcomes.NetworkError,
            TaskCanceledException or TimeoutException => CommandOutcomes.Timeout,
            OperationCanceledException => CommandOutcomes.Cancelled,
            _ => CommandOutcomes.UnexpectedError
        };
    }
}

/// <summary>The fixed outcome categories recorded in usage telemetry.</summary>
public static class CommandOutcomes
{
    public const string Success = "success";
    public const string UserError = "user_error";
    public const string ServiceError = "service_error";
    public const string AuthError = "auth_error";
    public const string NetworkError = "network_error";
    public const string Timeout = "timeout";
    public const string Cancelled = "cancelled";
    public const string UnexpectedError = "unexpected_error";

    internal static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        Success, UserError, ServiceError, AuthError, NetworkError, Timeout, Cancelled, UnexpectedError
    };
}

/// <summary>
/// Error text for clusters that use default authentication (<c>DefaultAzureCredential</c>, usually <c>az login</c>).
/// Failures there are often the active Azure CLI account being the wrong account or tenant for the cluster, so
/// the messages also point at named logins (<c>kusto auth login</c>) bound to the cluster.
/// </summary>
internal static class DefaultAuthenticationGuidance
{
    public const string CredentialUnavailable =
        "No Azure credential could be resolved. Run 'az login' and verify access to the target cluster. For sovereign clouds, make sure Azure CLI is set to the matching cloud with 'az cloud set'.";

    public const string AuthenticationFailed =
        "Authentication failed. Run 'az login' and verify that you can access this cluster. For sovereign clouds, make sure Azure CLI is set to the matching cloud with 'az cloud set'.";

    public const string AccessDenied =
        "Kusto rejected this request because your identity does not have access. Run 'az login' and verify access to the cluster and database. For sovereign clouds, make sure Azure CLI is set to the matching cloud with 'az cloud set'.";

    /// <summary>How to give this cluster its own account and tenant, independent of the active Azure CLI account.</summary>
    public static string SuggestNamedLogin(ResolvedCluster cluster)
    {
        var bind = cluster.Name is null
            ? $"'kusto cluster add <cluster-name> {cluster.Url} --login <name>'"
            : $"'kusto cluster set-login {cluster.Name} <name>'";
        return "If this cluster needs a different account or tenant than your active Azure CLI account, use a named login instead: " +
            $"run 'kusto auth login <name> --tenant <tenant> --account <user@domain>', then {bind}.";
    }
}
