using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Azure.Core;
using Azure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Kusto.Cli;

internal interface IAdxDashboardService
{
    Task<JsonObject> GetAsync(Guid id, CancellationToken cancellationToken);
    Task<JsonArray> ListAsync(CancellationToken cancellationToken);
    Task<JsonObject> CreateAsync(JsonObject definition, CancellationToken cancellationToken);
    Task<JsonObject> UpdateAsync(Guid id, JsonObject definition, CancellationToken cancellationToken);
    Task DeleteAsync(Guid id, CancellationToken cancellationToken);
}

internal sealed class AdxDashboardService(HttpClient client, TokenCredential credential, ILogger? bodyLogger = null) : IAdxDashboardService
{
    private const string ApiOrigin = "https://dashboards.kusto.windows.net";
    private static readonly TokenRequestContext TokenContext = new(["35e917a9-4d95-4062-9d97-5781291353b9/.default"]);
    private static readonly HttpClient SharedClient = new(new HttpClientHandler { AllowAutoRedirect = false });
    private readonly ILogger _bodyLogger = bodyLogger ?? NullLogger.Instance;

    public static AdxDashboardService Create(ILoggerFactory loggerFactory) => new(
        SharedClient,
        CliTelemetry.Current.WrapCredential(new AzureCliCredential()),
        loggerFactory.CreateLogger(HttpBodyLog.CategoryName));

    public Task<JsonObject> GetAsync(Guid id, CancellationToken cancellationToken) =>
        SendForObjectAsync(HttpMethod.Get, $"/dashboards/{id:D}", null, cancellationToken);

    public async Task<JsonArray> ListAsync(CancellationToken cancellationToken) =>
        await SendAsync(HttpMethod.Get, "/catalog/entries", null, cancellationToken) as JsonArray
        ?? throw new UserFacingException("ADX returned an unexpected dashboard catalog response.");

    public Task<JsonObject> CreateAsync(JsonObject definition, CancellationToken cancellationToken) =>
        SendForObjectAsync(HttpMethod.Post, "/dashboards", definition, cancellationToken);

    public async Task<JsonObject> UpdateAsync(Guid id, JsonObject definition, CancellationToken cancellationToken)
    {
        var updated = await SendForObjectAsync(HttpMethod.Put, $"/dashboards/{id:D}", definition, cancellationToken);
        var entry = new JsonObject
        {
            ["id"] = id.ToString("D"),
            ["title"] = updated["title"]?.DeepClone() ?? definition["title"]?.DeepClone(),
            ["createdAt"] = updated["createdAt"]?.DeepClone(),
            ["createdBy"] = updated["createdBy"]?.DeepClone(),
            ["updateOpenedAt"] = false
        };
        try
        {
            await SendAsync(HttpMethod.Put, "/catalog/entries", entry, cancellationToken);
        }
        catch (UserFacingException ex)
        {
            throw new UserFacingException($"Dashboard '{id:D}' was updated, but its catalog entry could not be updated. Open it by ID in Azure Data Explorer instead of retrying the update.", ex);
        }

        return updated;
    }

    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken)
    {
        await SendAsync(HttpMethod.Delete, $"/dashboards/{id:D}", null, cancellationToken);
        try
        {
            await SendAsync(HttpMethod.Delete, $"/catalog/entries/{id:D}", null, cancellationToken, allowNotFound: true);
        }
        catch (UserFacingException ex)
        {
            throw new UserFacingException($"Dashboard '{id:D}' was deleted, but its catalog entry could not be removed. Remove the stale entry in Azure Data Explorer.", ex);
        }
    }

    private async Task<JsonObject> SendForObjectAsync(HttpMethod method, string path, JsonObject? body, CancellationToken cancellationToken) =>
        await SendAsync(method, path, body, cancellationToken) as JsonObject
        ?? throw new UserFacingException("ADX returned an unexpected dashboard response.");

    private async Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonObject? body, CancellationToken cancellationToken, bool allowNotFound = false)
    {
        using var activity = KustoInstrumentation.ActivitySource.StartActivity("kusto dashboard request", ActivityKind.Client);
        activity?.SetTag("http.request.method", method.Method);
        try
        {
            return await SendCoreAsync(method, path, body, cancellationToken, allowNotFound);
        }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.GetType().Name);
            throw;
        }
    }

    private async Task<JsonNode?> SendCoreAsync(HttpMethod method, string path, JsonObject? body, CancellationToken cancellationToken, bool allowNotFound)
    {
        AccessToken token;
        try
        {
            token = await credential.GetTokenAsync(TokenContext, cancellationToken);
        }
        catch (AuthenticationFailedException ex)
        {
            throw new UserFacingException("Could not sign in to ADX dashboards. Install Azure CLI and run 'az login' as a user in the dashboard's tenant.", ex);
        }

        using var request = new HttpRequestMessage(method, ApiOrigin + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        if (body is not null)
        {
            var requestJson = body.ToJsonString();
            request.Content = new StringContent(requestJson, Encoding.UTF8, "application/json");
            HttpBodyLog.Request(_bodyLogger, method, request.RequestUri!, requestJson);
        }

        try
        {
            using var response = await client.SendAsync(request, cancellationToken);
            // Failed responses are only read when developer telemetry captures bodies.
            var json = response.IsSuccessStatusCode || HttpBodyLog.IsEnabled(_bodyLogger)
                ? await response.Content.ReadAsStringAsync(cancellationToken)
                : null;
            HttpBodyLog.Response(_bodyLogger, method, request.RequestUri!, (int)response.StatusCode, json);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new UserFacingException(response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized => "ADX rejected the Azure CLI sign-in. Run 'az login' in the dashboard's tenant.",
                    HttpStatusCode.Forbidden => "You do not have permission for this dashboard operation. Check the Azure CLI account and dashboard permissions.",
                    HttpStatusCode.NotFound => "ADX could not find the dashboard. Check the ID and whether your account has access.",
                    HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed =>
                        "ADX rejected the dashboard revision. Run 'kusto dashboard show <id> --format json', merge your changes, and retry.",
                    _ => "ADX rejected the dashboard operation. Check the dashboard and try again in Azure Data Explorer."
                });
            }

            return json!.Length == 0 ? null : JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            throw new UserFacingException("ADX returned an invalid dashboard response.");
        }
        catch (HttpRequestException)
        {
            throw new UserFacingException("Could not reach the ADX dashboard service. Check your connection and try again.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new UserFacingException("The ADX dashboard request timed out. Check the dashboard in Azure Data Explorer before retrying.");
        }
    }
}
