using System.Net;
using System.Text.Json.Nodes;
using Azure.Core;

namespace Kusto.Cli.Tests;

public sealed class DashboardTests
{
    private const string Id = "396c7563-2918-497c-8659-e03a43563376";
    private const string OtherId = "825be474-93ec-4d0f-8467-38027963920d";

    [Fact]
    public void ParseId_AcceptsDashboardLinkWithoutReusingItsQuery()
    {
        var id = DashboardDefinition.ParseId($"https://dataexplorer.azure.com/dashboards/{Id}?tile=example");
        Assert.Equal($"https://dataexplorer.azure.com/dashboards/{Id}", DashboardDefinition.GetUrl(id).AbsoluteUri);
    }

    [Theory]
    [InlineData("https://dataexplorer.azure.com.example.org/dashboards/" + Id)]
    [InlineData("https://u@dataexplorer.azure.com/dashboards/" + Id)]
    [InlineData("https://dataexplorer.azure.com:1234/dashboards/" + Id)]
    [InlineData("http://dataexplorer.azure.com/dashboards/" + Id)]
    public void ParseId_RejectsUntrustedUrls(string url) =>
        Assert.Throws<UserFacingException>(() => DashboardDefinition.ParseId(url));

    [Fact]
    public void ExportAndWrite_KeepUnknownPropertiesAndSeparateIdentityFromMetadata()
    {
        var input = JsonNode.Parse($$"""
            {"schema_version":93,"title":"A","id":"{{Id}}","eTag":"original","createdBy":"user","isDashboardEditor":true,
             "future":{"value":[1,{"flag":true}]} }
            """)!.AsObject();

        var exported = DashboardDefinition.ToPortable(input);
        Assert.Equal(DashboardDefinition.GetSchemaUrl("93"), exported["$schema"]!.GetValue<string>());
        Assert.False(exported.ContainsKey("createdBy"));
        Assert.False(exported.ContainsKey("isDashboardEditor"));
        Assert.Equal("original", exported["eTag"]!.GetValue<string>());

        var create = DashboardDefinition.PrepareCreate(exported);
        Assert.False(create.ContainsKey("id"));
        Assert.False(create.ContainsKey("eTag"));
        Assert.True(JsonNode.DeepEquals(input["future"], create["future"]));

        var update = DashboardDefinition.PrepareUpdate(exported, Guid.Parse(Id), null);
        Assert.Equal(Id, update["id"]!.GetValue<string>());
        Assert.Equal("original", update["eTag"]!.GetValue<string>());
        Assert.Throws<UserFacingException>(() => DashboardDefinition.PrepareUpdate(exported, Guid.Parse(Id), "different"));
        Assert.Throws<UserFacingException>(() => DashboardDefinition.PrepareUpdate(exported, Guid.Parse(OtherId), null));
        Assert.Throws<UserFacingException>(() => DashboardDefinition.PrepareUpdate(create, Guid.Parse(Id), null));
    }

    [Theory]
    [InlineData("20")]
    [InlineData("93")]
    public void Validate_UsesBundledSchemaAndReportsNestedPaths(string version)
    {
        var input = JsonNode.Parse($$"""
            {"schema_version":"{{version}}","title":"A","tiles":[],"parameters":[],"dataSources":[],
             "pages":[{"id":"{{Id}}","name":"Page 1"}]}
            """)!.AsObject();
        if (version == "93")
        {
            input["schema_version"] = 93;
            input["baseQueries"] = new JsonArray();
            input["queries"] = new JsonArray();
            input["embeddedApps"] = new JsonArray();
        }

        Assert.Equal(version, DashboardSchemaValidator.Validate(input));
        input["dataSources"] = new JsonArray(new JsonObject { ["id"] = "not-a-uuid" });
        var error = Assert.Throws<UserFacingException>(() => DashboardSchemaValidator.Validate(input));
        Assert.Contains("/dataSources/0", error.Message);
    }

    [Fact]
    public void Validate_RejectedSchemaUrlIsNotResolved()
    {
        var input = JsonNode.Parse("""{"schema_version":"93","$schema":"https://example.org/schema.json"}""")!.AsObject();
        var error = Assert.Throws<UserFacingException>(() => DashboardSchemaValidator.Validate(input));
        Assert.Contains("'$schema' URL", error.Message);
    }

    [Fact]
    public void SavedDashboards_ResolveByNameIdOrUrlAndRejectDuplicates()
    {
        var config = ClusterUtilities.NormalizeConfig(new KustoConfig
        {
            Dashboards =
            [
                new KnownDashboard { Name = " Buildout ", Id = Id.ToUpperInvariant() },
                new KnownDashboard { Name = "broken", Id = "not-a-uuid" }
            ]
        });

        var saved = Assert.Single(config.Dashboards!);
        Assert.Equal(("Buildout", Id), (saved.Name, saved.Id));
        Assert.Equal(Guid.Parse(Id), DashboardReferences.Resolve(config, "buildout"));
        Assert.Same(saved, DashboardReferences.Find(config, $"https://dataexplorer.azure.com/dashboards/{Id}"));
        Assert.Equal(Guid.Parse(OtherId), DashboardReferences.Resolve(config, OtherId));
        Assert.Contains("not a saved dashboard name", Assert.Throws<UserFacingException>(() => DashboardReferences.Resolve(config, "missing")).Message);

        Assert.Throws<UserFacingException>(() => DashboardReferences.EnsureCanSave(config, "BUILDOUT", Guid.Parse(OtherId)));
        Assert.Throws<UserFacingException>(() => DashboardReferences.EnsureCanSave(config, "another", Guid.Parse(Id)));
        Assert.Throws<UserFacingException>(() => DashboardReferences.EnsureCanSave(config, Id, Guid.Parse(OtherId)));
        DashboardReferences.EnsureCanSave(config, "another", Guid.Parse(OtherId));

        Assert.Null(ClusterUtilities.NormalizeConfig(new KustoConfig { Dashboards = [] }).Dashboards);
    }

    [Fact]
    public void Hints_SuggestSavingWithResolvedCommandAndAskUserFirstForAgents()
    {
        var agentHint = DashboardHints.BuildSaveHint(Guid.Parse(Id), "kusto-cli Feature Buildout!", isAgent: true);
        Assert.Equal(HintIds.SaveDashboard, agentHint.Id);
        Assert.Equal(Id, agentHint.ScopeKey);
        Assert.Contains($"kusto dashboard add kusto-cli-feature-buildout {Id}", agentHint.Text);
        Assert.Contains("ask the user", agentHint.Text);

        var humanHint = DashboardHints.BuildSaveHint(Guid.Parse(Id), "2024 report", isAgent: false);
        Assert.Contains($"kusto dashboard add <name> {Id}", humanHint.Text);
        Assert.DoesNotContain("AI agents", humanHint.Text);
    }

    [Fact]
    public void Hints_TestQueriesUseDataSourcesAndNameUndefinedParameters()
    {
        var config = new KustoConfig { Clusters = [new KnownCluster { Name = "tel", Url = "https://ddtelinsights.kusto.windows.net" }] };
        var dashboard = JsonNode.Parse("""
            {"dataSources":[
               {"clusterUri":"https://ddtelinsights.kusto.windows.net/","database":"DDTelInsights"},
               {"clusterUri":"https://ddtelinsights.kusto.windows.net","database":"DDTelInsights"},
               {"clusterUri":"http://insecure.example.org","database":"X"},
               {"kind":"other"}],
             "parameters":[{"kind":"duration","beginVariableName":"_startTime","endVariableName":"_endTime"}]}
            """)!.AsObject();

        var hint = DashboardHints.BuildTestQueriesHint(config, Guid.Parse(Id), dashboard, isAgent: true)!;

        Assert.Contains("kusto query \"<tile query>\" --cluster tel --database DDTelInsights.", hint.Text);
        Assert.DoesNotContain(" or ", hint.Text);
        Assert.DoesNotContain("insecure", hint.Text);
        Assert.Contains("(_startTime, _endTime)", hint.Text);
        Assert.Null(DashboardHints.BuildTestQueriesHint(config, Guid.Parse(Id), new JsonObject(), isAgent: false));
    }

    [Fact]
    public void TryFindProblem_WarnsOnlyForBundledVersions()
    {
        Assert.Contains("schema v93", DashboardSchemaValidator.TryFindProblem(new JsonObject { ["schema_version"] = 93 }));
        Assert.Null(DashboardSchemaValidator.TryFindProblem(new JsonObject { ["schema_version"] = "94" }));
    }

    [Fact]
    public void Validate_DoesNotReportAlternativesThatAnotherOneOfBranchSatisfied()
    {
        var input = JsonNode.Parse($$"""
            {"schema_version":93,"title":"A","tiles":[],"parameters":[],"dataSources":[],"baseQueries":[],"queries":[],"embeddedApps":[],
             "changeDetection":{"kind":"liveUpdates","minRefreshRate":"30s","fallbackRefreshRate":"1m"},
             "pages":[{"id":"{{Id}}","name":""}]}
            """)!.AsObject();

        var problem = DashboardSchemaValidator.TryFindProblem(input)!;

        Assert.Contains("/pages/0/name", problem);
        Assert.DoesNotContain("changeDetection", problem);
        Assert.DoesNotContain("'properties'", problem);
    }

    [Fact]
    public async Task Update_ServiceSendsOriginalTagAndNeverRetriesConflict()
    {
        using var handler = new ConflictHandler();
        using var http = new HttpClient(handler);
        var service = new AdxDashboardService(http, new FakeCredential());

        var error = await Assert.ThrowsAsync<UserFacingException>(() => service.UpdateAsync(
            Guid.Parse(Id), new JsonObject { ["eTag"] = "original" }, CancellationToken.None));

        Assert.Contains("merge your changes", error.Message);
        Assert.Equal(1, handler.Requests);
    }

    private sealed class ConflictHandler : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            Assert.Equal(HttpMethod.Put, request.Method);
            Assert.Equal($"https://dashboards.kusto.windows.net/dashboards/{Id}", request.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer fake", request.Headers.Authorization!.ToString());
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!.AsObject();
            Assert.Equal("original", body["eTag"]!.GetValue<string>());
            return new HttpResponseMessage(HttpStatusCode.Conflict);
        }
    }

    private sealed class FakeCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            Assert.Equal(["35e917a9-4d95-4062-9d97-5781291353b9/.default"], requestContext.Scopes);
            return new AccessToken("fake", DateTimeOffset.UtcNow.AddHours(1));
        }

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }
}
