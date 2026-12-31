using FluentAssertions;
using Fulow.Api.AppStartup;
using Fulow.Application.Utils.Constants;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;
using Milvasoft.Components.Rest.Request;
using Milvasoft.DataAccess.EfCore.Utils.LookupModels;
using System.Text.Json.Nodes;

namespace Fulow.UnitTests.InfrastructureTests;

/// <summary>
/// <see cref="StartupExtensions.AddOpenApi"/>: the document carries the API information and the request examples.
/// </summary>
[Trait("Infrastructure Unit Tests", "OpenAPI document.")]
public class OpenApiDocumentTests
{
    [Fact]
    public async Task AddOpenApi_ShouldDescribeTheApi()
    {
        var document = await GetDocumentAsync();

        document["info"].ToJsonString().Should().Be(JsonNode.Parse("""
            {
              "title": "Fulow Api",
              "description": "Fulow api.",
              "termsOfService": "https://www.milvasoft.com",
              "contact": { "name": "Fulow", "url": "https://www.milvasoft.com", "email": "info@milvasoft.com" },
              "version": "v1"
            }
            """).ToJsonString());
    }

    [Fact]
    public async Task AddOpenApi_ShouldGiveAnExampleOfAListRequest()
    {
        var schemas = (await GetDocumentAsync())["components"]["schemas"];

        // Derived requests get it too.
        foreach (var schema in (string[])[nameof(ListRequest), nameof(TestListRequest)])
            schemas[schema]["example"].ToJsonString().Should().Be(JsonNode.Parse("""
                {
                  "pageNumber": 1,
                  "rowCount": 10,
                  "filtering": { "mergeType": 0, "criterias": [{ "filterBy": "Id", "value": 1, "otherValue": null, "type": 5 }] },
                  "sorting": { "sortBy": "Id", "type": 0 },
                  "aggregation": { "criterias": [{ "aggregateBy": "Id", "type": 3 }] }
                }
                """).ToJsonString());
    }

    [Fact]
    public async Task AddOpenApi_ShouldGiveAnExampleOfALookupRequest()
    {
        var parameter = (await GetDocumentAsync())["components"]["schemas"][nameof(LookupRequest)]["example"]["parameters"][0];

        parameter["entityName"].GetValue<string>().Should().Be("User");
        parameter["requestedPropertyNames"][0].GetValue<string>().Should().Be("Name");
        parameter["filtering"]["criterias"][0]["filterBy"].GetValue<string>().Should().Be("Name");
        parameter["sorting"]["sortBy"].GetValue<string>().Should().Be("Id");
    }

    [Fact]
    public async Task AddOpenApi_ShouldNotGiveAnExampleOfOtherTypes()
        => (await GetDocumentAsync())["components"]["schemas"][nameof(OtherRequest)]["example"].Should().BeNull();

    private static async Task<JsonNode> GetDocumentAsync()
    {
        var builder = WebApplication.CreateBuilder();

        builder.WebHost.UseUrls("http://127.0.0.1:0");

        // The scheme provider of the bearer transformer; AddAuthentication would also load the data protection keys of the machine.
        builder.Services.AddAuthenticationCore();
        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddOpenApi([]);

        await using var app = builder.Build();

        app.MapPost("/list", (ListRequest request) => Results.Ok()).WithGroupName(GlobalConstant.DefaultApiVersion);
        app.MapPost("/derived", (TestListRequest request) => Results.Ok()).WithGroupName(GlobalConstant.DefaultApiVersion);
        app.MapPost("/lookups", (LookupRequest request) => Results.Ok()).WithGroupName(GlobalConstant.DefaultApiVersion);
        app.MapPost("/other", (OtherRequest request) => Results.Ok()).WithGroupName(GlobalConstant.DefaultApiVersion);

        await app.StartAsync();

        var document = await app.Services.GetRequiredKeyedService<IOpenApiDocumentProvider>(GlobalConstant.DefaultApiVersion).GetOpenApiDocumentAsync();

        return JsonNode.Parse(await document.SerializeAsJsonAsync(OpenApiSpecVersion.OpenApi3_0));
    }

    private sealed record TestListRequest : ListRequest;

    private sealed record OtherRequest(string Name, int Count);
}
