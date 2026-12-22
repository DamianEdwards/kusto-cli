using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Kusto.Cli;

public sealed class KustoHttpService(
    HttpClient httpClient,
    ITokenProvider tokenProvider,
    ILogger<KustoHttpService> logger,
    ILogger? bodyLogger = null) : IKustoService
{
    private readonly HttpClient _httpClient = httpClient;
    private readonly ITokenProvider _tokenProvider = tokenProvider;
    private readonly ILogger<KustoHttpService> _logger = logger;
    private readonly ILogger _bodyLogger = bodyLogger ?? NullLogger.Instance;

    public Task<TabularData> ExecuteManagementCommandAsync(
        ResolvedCluster cluster,
        string? database,
        string command,
        IReadOnlyDictionary<string, string>? queryParameters,
        CancellationToken cancellationToken)
    {
        return ExecuteManagementCommandCoreAsync(cluster, database, command, queryParameters, cancellationToken);
    }

    public Task<QueryExecutionResult> ExecuteQueryAsync(
        ResolvedCluster cluster,
        string database,
        string query,
        bool includeStatistics,
        CancellationToken cancellationToken)
        => ExecuteQueryAsync(cluster, database, query, includeStatistics, null, cancellationToken);

    public async Task<QueryExecutionResult> ExecuteQueryAsync(
        ResolvedCluster cluster,
        string database,
        string query,
        bool includeStatistics,
        TimeSpan? timeout,
        CancellationToken cancellationToken)
    {
        var payload = new KustoRequestPayload { Db = database, Csl = query };
        if (timeout is { } serverTimeout)
        {
            payload.Properties = new KustoRequestProperties
            {
                Options = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["servertimeout"] = KustoTimeouts.FormatServerTimeout(serverTimeout)
                }
            };
        }

        var tables = await ExecuteAsync(
            cluster,
            "/v2/rest/query",
            payload,
            database,
            KustoTimeouts.GetClientTimeout(timeout),
            cancellationToken);
        var primaryResult = SelectPrimaryResult(tables);

        return new QueryExecutionResult(
            new TabularData(primaryResult.Columns, primaryResult.Rows),
            KustoWebExplorerUrlBuilder.Build(cluster.Url, database, query),
            includeStatistics ? KustoQueryStatisticsExtractor.Extract(tables) : null,
            KustoVisualizationExtractor.Extract(tables));
    }

    private async Task<TabularData> ExecuteManagementCommandCoreAsync(
        ResolvedCluster cluster,
        string? database,
        string command,
        IReadOnlyDictionary<string, string>? queryParameters,
        CancellationToken cancellationToken)
    {
        var db = string.IsNullOrWhiteSpace(database) ? "NetDefaultDB" : database;
        var payload = new KustoRequestPayload
        {
            Db = db,
            Csl = command
        };

        if (queryParameters is { Count: > 0 })
        {
            payload.Properties = new KustoRequestProperties
            {
                Parameters = queryParameters.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)
            };
        }

        var tables = await ExecuteAsync(cluster, "/v1/rest/mgmt", payload, database, KustoTimeouts.DefaultClientTimeout, cancellationToken);
        var primaryResult = SelectPrimaryResult(tables);
        return new TabularData(primaryResult.Columns, primaryResult.Rows);
    }

    private async Task<List<ParsedKustoTable>> ExecuteAsync(
        ResolvedCluster cluster,
        string endpointPath,
        KustoRequestPayload payload,
        string? database,
        TimeSpan clientTimeout,
        CancellationToken cancellationToken)
    {
        var clusterUrl = cluster.Url;
        var requestUri = new Uri($"{ClusterUtilities.NormalizeClusterUrl(clusterUrl)}{endpointPath}");
        var requestKind = endpointPath == "/v2/rest/query" ? "query" : "mgmt";
        using var activity = KustoInstrumentation.ActivitySource.StartActivity($"kusto {requestKind}", ActivityKind.Client);
        activity?.SetTag("server.address", requestUri.Host);
        activity?.SetTag("db.namespace", database);
        activity?.SetTag("db.query.text", payload.Csl);
        activity?.SetTag("kusto.request.kind", requestKind);
        var startTimestamp = Stopwatch.GetTimestamp();
        var outcome = "failure";
        try
        {
            var tables = await ExecuteCoreAsync(cluster, requestUri, payload, database, clientTimeout, activity, cancellationToken);
            activity?.SetTag("kusto.result.table_count", tables.Count);
            outcome = "success";
            return tables;
        }
        catch (Exception ex) when (MarkFailed(activity, ex))
        {
            throw;
        }
        finally
        {
            KustoInstrumentation.RequestDuration.Record(
                Stopwatch.GetElapsedTime(startTimestamp).TotalSeconds,
                new KeyValuePair<string, object?>("kusto.request.kind", requestKind),
                new KeyValuePair<string, object?>("kusto.request.outcome", outcome));
        }
    }

    private static bool MarkFailed(Activity? activity, Exception exception)
    {
        activity?.SetStatus(ActivityStatusCode.Error, exception.GetType().Name);
        return false;
    }

    private async Task<List<ParsedKustoTable>> ExecuteCoreAsync(
        ResolvedCluster cluster,
        Uri requestUri,
        KustoRequestPayload payload,
        string? database,
        TimeSpan clientTimeout,
        Activity? activity,
        CancellationToken cancellationToken)
    {
        var token = await _tokenProvider.GetTokenAsync(cluster, cancellationToken);

        var payloadJson = JsonSerializer.Serialize(payload, KustoJsonSerializerContext.Default.KustoRequestPayload);
        using var request = new HttpRequestMessage(HttpMethod.Post, requestUri)
        {
            Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        HttpBodyLog.Request(_bodyLogger, request.Method, requestUri, payloadJson);

        // The client-side timeout is per request (HttpClient.Timeout may be shorter; whichever fires first wins).
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(clientTimeout);
        try
        {
            using var response = await _httpClient.SendAsync(request, timeoutSource.Token);
            activity?.SetTag("http.response.status_code", (int)response.StatusCode);
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(timeoutSource.Token);
                HttpBodyLog.Response(_bodyLogger, request.Method, requestUri, (int)response.StatusCode, body);
                _logger.LogError("Kusto request to {Uri} failed with status code {StatusCode}. Body: {Body}", requestUri, (int)response.StatusCode, body);
                throw new UserFacingException(
                    CreateUserFacingError(response.StatusCode, body, cluster, database),
                    new KustoServiceErrorException((int)response.StatusCode, ExtractErrorCode(body)));
            }

            var responseBody = await response.Content.ReadAsStringAsync(timeoutSource.Token);
            HttpBodyLog.Response(_bodyLogger, request.Method, requestUri, (int)response.StatusCode, responseBody);
            var tables = ParseTables(responseBody);
            if (tables.Count == 0)
            {
                throw new UserFacingException("Kusto response did not contain any result tables.");
            }

            return tables;
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Our per-request timeout or HttpClient.Timeout fired, not the caller.
            var waited = timeoutSource.IsCancellationRequested ? clientTimeout : (TimeSpan?)null;
            throw new UserFacingException(KustoTimeouts.CreateTimeoutMessage(waited), ex);
        }
    }

    private static ParsedKustoTable SelectPrimaryResult(List<ParsedKustoTable> tables)
    {
        return
            tables.FirstOrDefault(t => string.Equals(t.TableKind, "PrimaryResult", StringComparison.OrdinalIgnoreCase)) ??
            tables.FirstOrDefault(t => string.Equals(t.TableName, "PrimaryResult", StringComparison.OrdinalIgnoreCase)) ??
            tables.FirstOrDefault(t => t.Rows.Count > 0) ??
            tables[0];
    }

    private static List<ParsedKustoTable> ParseTables(string responseBody)
    {
        // Failures can arrive after HTTP 200; discard the entire result if the stream reports one.
        // https://learn.microsoft.com/en-us/kusto/concepts/partial-query-failures
        try
        {
            using var document = JsonDocument.Parse(responseBody);
            var root = document.RootElement;
            var tables = new List<ParsedKustoTable>();

            if (root.ValueKind == JsonValueKind.Object)
            {
                ThrowIfExecutionFailed(root);
                if (TryGetPropertyIgnoreCase(root, "Tables", out var tablesElement) && tablesElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var tableElement in tablesElement.EnumerateArray())
                    {
                        if (tableElement.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        tables.Add(ParseTable(tableElement));
                    }
                }
            }
            else if (root.ValueKind == JsonValueKind.Array)
            {
                foreach (var frame in root.EnumerateArray())
                {
                    if (frame.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    ThrowIfExecutionFailed(frame);
                    var frameType = GetStringProperty(frame, "FrameType");
                    if (!string.Equals(frameType, "DataTable", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    tables.Add(ParseTable(frame));
                }
            }

            foreach (var table in tables)
            {
                if (TryGetFailedQueryStatus(table, out var statusError))
                {
                    throw KustoExecutionErrors.CreateException(statusError);
                }
            }

            return tables;
        }
        catch (JsonException ex)
        {
            throw new UserFacingException("Kusto returned an unexpected response format.", ex);
        }
    }

    private static void ThrowIfExecutionFailed(JsonElement element)
    {
        if (TryGetPropertyIgnoreCase(element, "error", out var error) &&
            error.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            throw CreateExecutionFailure(error);
        }

        if (!string.Equals(GetStringProperty(element, "FrameType"), "DataSetCompletion", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // Completion flags are part of the public v2 response contract.
        // https://learn.microsoft.com/en-us/kusto/api/rest/response-v2#datasetcompletion
        if ((TryGetPropertyIgnoreCase(element, "HasErrors", out var hasErrors) && hasErrors.ValueKind == JsonValueKind.True) ||
            (TryGetPropertyIgnoreCase(element, "Cancelled", out var cancelled) && cancelled.ValueKind == JsonValueKind.True) ||
            (TryGetPropertyIgnoreCase(element, "OneApiErrors", out var errors) &&
                errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0))
        {
            throw CreateExecutionFailure(element);
        }
    }

    private static UserFacingException CreateExecutionFailure(JsonElement details)
        => KustoExecutionErrors.CreateException(KustoExecutionErrors.Find(details));

    private static bool TryGetFailedQueryStatus(ParsedKustoTable table, out KustoInlineError? error)
    {
        error = null;
        var isStatusTable = string.Equals(table.TableKind, "QueryCompletionInformation", StringComparison.OrdinalIgnoreCase) ||
            (string.IsNullOrEmpty(table.TableKind) && string.Equals(table.TableName, "QueryStatus", StringComparison.OrdinalIgnoreCase));
        if (!isStatusTable)
        {
            return false;
        }

        var severityColumn = FindColumn(table, "Severity");
        var severityNameColumn = FindColumn(table, "SeverityName");
        var descriptionColumn = FindColumn(table, "StatusDescription");
        var codeColumn = FindColumn(table, "StatusCode");
        foreach (var row in table.Rows)
        {
            var failed =
                (severityColumn >= 0 && int.TryParse(row[severityColumn], out var severity) && severity <= 2) ||
                (severityNameColumn >= 0 && string.Equals(row[severityNameColumn], "Error", StringComparison.OrdinalIgnoreCase));
            if (!failed)
            {
                continue;
            }

            var description = descriptionColumn >= 0 ? row[descriptionColumn] : null;
            var code = codeColumn >= 0 ? row[codeColumn] : null;
            if (!string.IsNullOrWhiteSpace(description) || !string.IsNullOrWhiteSpace(code))
            {
                error = new KustoInlineError(string.IsNullOrWhiteSpace(code) ? null : code, description, null, null);
            }

            return true;
        }

        return false;
    }

    private static int FindColumn(ParsedKustoTable table, string name)
    {
        for (var column = 0; column < table.Columns.Count; column++)
        {
            if (string.Equals(table.Columns[column], name, StringComparison.OrdinalIgnoreCase))
            {
                return column;
            }
        }

        return -1;
    }

    private static ParsedKustoTable ParseTable(JsonElement tableElement)
    {
        var tableName = GetStringProperty(tableElement, "TableName");
        var tableKind = GetStringProperty(tableElement, "TableKind");
        var columns = new List<string>();
        var rows = new List<IReadOnlyList<string?>>();

        if (TryGetPropertyIgnoreCase(tableElement, "Columns", out var columnsElement) &&
            columnsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var column in columnsElement.EnumerateArray())
            {
                if (column.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                columns.Add(GetStringProperty(column, "ColumnName") ??
                    GetStringProperty(column, "Name") ??
                    string.Empty);
            }
        }

        if (TryGetPropertyIgnoreCase(tableElement, "Rows", out var rowsElement) &&
            rowsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var row in rowsElement.EnumerateArray())
            {
                if (row.ValueKind == JsonValueKind.Object)
                {
                    // Kusto reports a failure mid-table as an object row, such as { "OneApiErrors": [...] }.
                    throw CreateExecutionFailure(row);
                }

                if (row.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                var rowValues = row.EnumerateArray().ToArray();
                var values = new string?[columns.Count == 0 ? rowValues.Length : columns.Count];
                for (var i = 0; i < values.Length; i++)
                {
                    if (i >= rowValues.Length)
                    {
                        values[i] = string.Empty;
                        continue;
                    }

                    values[i] = Convert(rowValues[i]);
                }

                rows.Add(values);
            }
        }

        return new ParsedKustoTable(tableName, tableKind, columns, rows);
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement element, string propertyName, out JsonElement value)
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

    private static string? GetStringProperty(JsonElement element, string propertyName)
    {
        return TryGetPropertyIgnoreCase(element, propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static string? Convert(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.Null => null,
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number => element.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Undefined => null,
            _ => element.GetRawText()
        };
    }

    private static string CreateUserFacingError(
        HttpStatusCode statusCode,
        string responseBody,
        ResolvedCluster cluster,
        string? database)
    {
        var detail = ExtractActionableDetail(responseBody);
        var targetContext = CreateTargetContext(cluster.Url, database);
        var isTimeoutStatus = statusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout;
        if (statusCode == HttpStatusCode.BadRequest && TryCreateLimitError(responseBody) is { } limitMessage)
        {
            return limitMessage;
        }
        if (isTimeoutStatus || (statusCode is not (HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) && LooksLikeTimeout(detail)))
        {
            return string.IsNullOrWhiteSpace(detail)
                ? KustoTimeouts.CreateTimeoutMessage(null)
                : $"Kusto stopped the request: {detail} {KustoTimeouts.Guidance}";
        }

        return statusCode switch
        {
            HttpStatusCode.BadRequest => string.IsNullOrWhiteSpace(detail)
                ? $"Kusto rejected the query or command{targetContext}. Check your syntax and verify that the selected cluster and database match the query or command."
                : $"Kusto rejected the query or command: {detail}",
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => CreateAccessDeniedError(cluster),
            _ => string.IsNullOrWhiteSpace(detail)
                ? "Kusto request failed. Verify the cluster, database, and your access."
                : $"Kusto request failed: {detail}"
        };
    }

    /// <summary>
    /// Kusto's error code from a failed response: the <c>Code:</c> prefix of a text body (for example
    /// <c>BadRequest_EntityNotFound: Request is invalid ...</c>) or <c>error.code</c> of a OneApiError JSON body.
    /// </summary>
    internal static string? ExtractErrorCode(string? responseBody)
    {
        var trimmed = responseBody?.TrimStart() ?? string.Empty;
        if (trimmed.StartsWith('{'))
        {
            try
            {
                using var document = JsonDocument.Parse(trimmed);
                return KustoExecutionErrors.Find(document.RootElement)?.Code;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        var colon = trimmed.IndexOf(':');
        if (colon <= 0)
        {
            return null;
        }

        var candidate = trimmed[..colon];
        return candidate.All(character => char.IsAsciiLetterOrDigit(character) || character == '_') && char.IsAsciiLetter(candidate[0])
            ? candidate
            : null;
    }

    // Only the phrase Kusto uses for timeouts ("Request timed out", "Query execution has timed out"); a bare
    // "timeout" also matches identifiers such as a ConnectTimeout column in unrelated errors.
    private static bool LooksLikeTimeout(string? text)
        => text is not null && text.Contains("timed out", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Kusto rejects some over-limit queries with HTTP 400, as text ("LimitsExceeded: Request is invalid ...") or as a
    /// OneApiError JSON body. Those get the same limit advice as limits reported inside a result stream.
    /// </summary>
    private static string? TryCreateLimitError(string responseBody)
    {
        const string LimitsPrefix = "LimitsExceeded:";
        var trimmed = responseBody?.TrimStart() ?? string.Empty;
        KustoInlineError? error = null;
        if (trimmed.StartsWith(LimitsPrefix, StringComparison.OrdinalIgnoreCase))
        {
            error = new KustoInlineError("LimitsExceeded", ExtractActionableDetail(trimmed[LimitsPrefix.Length..]), null, null);
        }
        else if (trimmed.StartsWith('{'))
        {
            try
            {
                using var document = JsonDocument.Parse(trimmed);
                error = KustoExecutionErrors.Find(document.RootElement);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        return KustoExecutionErrors.IsLimit(error) ? KustoExecutionErrors.CreateRequestLimitMessage(error) : null;
    }

    private static string CreateAccessDeniedError(ResolvedCluster cluster)
    {
        if (ClusterAuthenticationModes.IsWam(cluster.Authentication))
        {
            var account = cluster.Authentication.Account;
            var accountContext = string.IsNullOrWhiteSpace(account) ? string.Empty : $" as '{account}'";
            var clusterReference = cluster.Name ?? cluster.Url;
            return $"Kusto rejected this request because the signed-in Windows account does not have access{accountContext}. " +
                $"Verify the account has access to the cluster and database, then run 'kusto cluster login {clusterReference}' to re-authenticate.";
        }

        if (ClusterAuthenticationModes.IsLogin(cluster.Authentication))
        {
            var login = cluster.Authentication.Login;
            return $"Kusto rejected this request because the account for login '{login}' does not have access. " +
                $"Verify that account has access to the cluster and database (run 'kusto auth list' to see the account and tenant), or bind the cluster to another login with 'kusto cluster set-login {cluster.Name ?? cluster.Url} <login>'.";
        }

        return $"{DefaultAuthenticationGuidance.AccessDenied} {DefaultAuthenticationGuidance.SuggestNamedLogin(cluster)}";
    }

    private static string? ExtractActionableDetail(string responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return null;
        }

        var lines = responseBody.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var line in lines)
        {
            var normalizedLine = line;
            if (normalizedLine.StartsWith("Bad request:", StringComparison.OrdinalIgnoreCase))
            {
                normalizedLine = normalizedLine["Bad request:".Length..].Trim();
            }
            else if (normalizedLine.StartsWith("General_BadRequest:", StringComparison.OrdinalIgnoreCase))
            {
                normalizedLine = normalizedLine["General_BadRequest:".Length..].Trim();
            }

            if (string.IsNullOrWhiteSpace(normalizedLine))
            {
                continue;
            }

            if (normalizedLine.StartsWith("Error details:", StringComparison.OrdinalIgnoreCase) ||
                normalizedLine.Contains("ClientRequestId=", StringComparison.OrdinalIgnoreCase) ||
                normalizedLine.Contains("ActivityId=", StringComparison.OrdinalIgnoreCase) ||
                normalizedLine.Contains("Timestamp=", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(normalizedLine, "Request is invalid and cannot be executed.", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return normalizedLine;
        }

        return null;
    }

    private static string CreateTargetContext(string clusterUrl, string? database)
    {
        var normalizedClusterUrl = ClusterUtilities.NormalizeClusterUrl(clusterUrl);
        return string.IsNullOrWhiteSpace(database)
            ? $" for cluster '{normalizedClusterUrl}'"
            : $" for cluster '{normalizedClusterUrl}' and database '{database}'";
    }
}
