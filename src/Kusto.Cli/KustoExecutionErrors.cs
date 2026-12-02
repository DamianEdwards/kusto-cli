using System.Text.Json;

namespace Kusto.Cli;

/// <summary>An error Kusto reported inside a result stream (a OneApiError, a completion frame, or a query-status row).</summary>
internal sealed record KustoInlineError(string? Code, string? Message, string? Type, bool? Permanent);

/// <summary>
/// Turns errors that Kusto reports inside an HTTP 200 result stream into concise, actionable messages. The results of
/// such a request are always discarded; the message keeps Kusto's reason (one line, no stack trace) and routes
/// timeouts and query limits to the matching guidance.
/// </summary>
internal static class KustoExecutionErrors
{
    public const string GenericMessage =
        "Kusto reported an execution failure or cancellation. The returned results must not be used.";

    public const string LimitGuidance =
        "Return less data (summarize, project fewer columns, or add 'take'), or narrow the query (a shorter time range or more filters).";

    private const int MaxDetailLength = 400;
    private const int MaxSearchDepth = 6;

    private static readonly string[] LimitMarkers =
    [
        "LimitsExceeded",
        "E_QUERY_RESULT_SET_TOO_LARGE",
        "80DA0003",
        "E_LOW_MEMORY_CONDITION",
        "80DA0007",
        "E_RUNAWAY_QUERY",
        "exceeded the allowed limits",
        "exceeded memory",
        "memory resources",
    ];

    /// <summary>Finds the first error object in a frame, row, or OneApiErrors array, or returns null.</summary>
    public static KustoInlineError? Find(JsonElement element) => Find(element, 0);

    public static UserFacingException CreateException(KustoInlineError? error)
        => new(CreateMessage(error));

    /// <summary>Message for a request Kusto rejected outright (non-200) because of a query limit; no results were returned.</summary>
    public static string CreateRequestLimitMessage(KustoInlineError? error)
    {
        var detail = FormatDetail(error);
        return detail is null
            ? $"Kusto stopped the query because it exceeded a query limit. {LimitGuidance}"
            : $"Kusto stopped the query because it exceeded a query limit: {detail} {LimitGuidance}";
    }

    public static string CreateMessage(KustoInlineError? error)
    {
        var detail = FormatDetail(error);
        if (IsTimeout(error))
        {
            var lead = detail is null
                ? "Kusto stopped the query because it timed out, so its partial results were discarded."
                : $"Kusto stopped the query because it timed out, so its partial results were discarded: {detail}";
            return $"{lead} {KustoTimeouts.Guidance}";
        }

        if (IsLimit(error))
        {
            var lead = detail is null
                ? "Kusto stopped the query because it exceeded a query limit, so its partial results were discarded."
                : $"Kusto stopped the query because it exceeded a query limit, so its partial results were discarded: {detail}";
            return $"{lead} {LimitGuidance}";
        }

        if (detail is null)
        {
            return GenericMessage;
        }

        var message = $"Kusto reported an execution failure, so the returned results were discarded: {detail}";
        return error?.Permanent == false ? $"{message} This may be temporary; try again." : message;
    }

    internal static bool IsTimeout(KustoInlineError? error)
    {
        if (error is null)
        {
            return false;
        }

        // Codes and exception types are identifiers, so "Timeout" there is a real signal; free text only counts
        // when it uses Kusto's timeout wording (a bare "timeout" could be a column name such as ConnectTimeout).
        return Contains(error.Code, "Timeout") ||
            Contains(error.Type, "Timeout") ||
            Contains(error.Message, "timed out") ||
            Contains(error.Message, "execution timeout");
    }

    internal static bool IsLimit(KustoInlineError? error)
        => error is not null &&
            LimitMarkers.Any(marker => Contains(error.Code, marker) || Contains(error.Type, marker) || Contains(error.Message, marker));

    private static KustoInlineError? Find(JsonElement element, int depth)
    {
        if (depth > MaxSearchDepth)
        {
            return null;
        }

        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                if (Find(item, depth + 1) is { } nested)
                {
                    return nested;
                }
            }

            return null;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (TryGetProperty(element, "OneApiErrors", out var oneApiErrors) &&
            oneApiErrors.ValueKind == JsonValueKind.Array &&
            Find(oneApiErrors, depth + 1) is { } fromList)
        {
            return fromList;
        }

        if (TryGetProperty(element, "error", out var error))
        {
            if (error.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(error.GetString()))
            {
                return new KustoInlineError(null, error.GetString(), null, null);
            }

            if (error.ValueKind == JsonValueKind.Object && Find(error, depth + 1) is { } nested)
            {
                return nested;
            }
        }

        var code = GetString(element, "code");
        var message = GetString(element, "@message") ?? GetString(element, "message");
        var type = GetString(element, "@type");
        if (code is null && message is null && type is null)
        {
            return null;
        }

        bool? permanent = TryGetProperty(element, "@permanent", out var permanentElement)
            ? permanentElement.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null
            }
            : null;
        return new KustoInlineError(code, message, type, permanent);
    }

    /// <summary>Kusto's reason as one line: the first non-empty line of the message, without stack frames.</summary>
    private static string? FormatDetail(KustoInlineError? error)
    {
        if (error is null)
        {
            return null;
        }

        var line = error.Message?
            .ReplaceLineEndings("\n")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(candidate => !candidate.StartsWith("at ", StringComparison.Ordinal));
        if (string.IsNullOrWhiteSpace(line) ||
            string.Equals(line, "Request is invalid and cannot be executed.", StringComparison.OrdinalIgnoreCase))
        {
            line = null;
        }

        var code = string.IsNullOrWhiteSpace(error.Code) ? null : error.Code.Trim();
        if (line is null)
        {
            return code is null ? null : $"{code}.";
        }

        while (line.EndsWith("..", StringComparison.Ordinal))
        {
            line = line[..^1];
        }

        if (line.Length > MaxDetailLength)
        {
            line = line[..MaxDetailLength].TrimEnd() + "...";
        }
        else if (!line.EndsWith('.') && !line.EndsWith('!') && !line.EndsWith('?'))
        {
            line += ".";
        }

        return code is null || line.Contains(code, StringComparison.OrdinalIgnoreCase) ? line : $"{code}: {line}";
    }

    private static bool Contains(string? text, string value)
        => text is not null && text.Contains(value, StringComparison.OrdinalIgnoreCase);

    private static string? GetString(JsonElement element, string propertyName)
        => TryGetProperty(element, propertyName, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()
            : null;

    private static bool TryGetProperty(JsonElement element, string propertyName, out JsonElement value)
    {
        if (element.TryGetProperty(propertyName, out value))
        {
            return true;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }
}
