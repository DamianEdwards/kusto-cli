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
            CredentialUnavailableException => "No Azure credential could be resolved. Run 'az login' and verify access to the target cluster. For sovereign clouds, make sure Azure CLI is set to the matching cloud with 'az cloud set'.",
            AuthenticationFailedException => "Authentication failed. Run 'az login' and verify that you can access this cluster. For sovereign clouds, make sure Azure CLI is set to the matching cloud with 'az cloud set'.",
            HttpRequestException => "The request to Kusto failed. Verify the cluster URL and your network connectivity.",
            TaskCanceledException => KustoTimeouts.CreateTimeoutMessage(null),
            _ => "The command failed unexpectedly. Check the log file for details."
        };
    }
}
