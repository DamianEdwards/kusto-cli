using Microsoft.Extensions.Logging;

namespace Kusto.Cli;

/// <summary>
/// Logs HTTP request and response bodies for developer telemetry. Entries use <see cref="CategoryName"/>, which
/// only the OTLP log exporter receives (the file, console, and stderr loggers filter it out), so bodies are
/// captured only when developer telemetry exports logs. Bodies are capped at <see cref="MaxBodyLength"/>
/// characters. Only bodies are logged, never headers, so bearer tokens are never included.
/// </summary>
internal static class HttpBodyLog
{
    public const string CategoryName = "Kusto.Cli.Http.Bodies";

    public const LogLevel Level = LogLevel.Debug;

    /// <summary>Keeps a single large result from exceeding OTLP message size limits.</summary>
    internal const int MaxBodyLength = 256 * 1024;

    private static readonly EventId RequestBodyEvent = new(1, "HttpRequestBody");
    private static readonly EventId ResponseBodyEvent = new(2, "HttpResponseBody");

    public static bool IsEnabled(ILogger logger) => logger.IsEnabled(Level);

    public static void Request(ILogger logger, HttpMethod method, Uri uri, string? body)
        => Write(logger, RequestBodyEvent, method, uri, statusCode: null, body);

    public static void Response(ILogger logger, HttpMethod method, Uri uri, int statusCode, string? body)
        => Write(logger, ResponseBodyEvent, method, uri, statusCode, body);

    private static void Write(ILogger logger, EventId eventId, HttpMethod method, Uri uri, int? statusCode, string? body)
    {
        if (body is null || !IsEnabled(logger))
        {
            return;
        }

        var truncated = body.Length > MaxBodyLength;
        var text = truncated ? body[..(char.IsHighSurrogate(body[MaxBodyLength - 1]) ? MaxBodyLength - 1 : MaxBodyLength)] : body;
        var url = uri.ToString();
        var direction = statusCode is null ? "request" : $"response {statusCode}";
        var message = $"{method.Method} {url} {direction} body ({body.Length} chars{(truncated ? ", truncated" : "")})";
        var attributes = new List<KeyValuePair<string, object?>>(6)
        {
            new("http.request.method", method.Method),
            new("url.full", url)
        };
        if (statusCode is { } code)
        {
            attributes.Add(new("http.response.status_code", code));
        }

        attributes.Add(new(statusCode is null ? "kusto.http.request.body" : "kusto.http.response.body", text));
        attributes.Add(new("kusto.http.body.length", body.Length));
        attributes.Add(new("kusto.http.body.truncated", truncated));

        // The body is an attribute, not part of the message, so OTLP doesn't carry it twice.
        logger.Log(Level, eventId, attributes, null, (_, _) => message);
    }
}
