using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;
using Milvasoft.Components.Rest.Enums;
using Milvasoft.DataAccess.EfCore.Utils.LookupModels;
using System.Text.Json;

namespace Fulow.Infrastructure.Utils.OpenApi;

/// <summary>
/// Adds an example to the <see cref="LookupRequest"/> schema. The list request examples come from <c>AddMilvaListRequestExamples</c>.
/// </summary>
public class LookupExampleSchemaTransformer : IOpenApiSchemaTransformer
{
    private readonly JsonSerializerOptions _jsonSerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    /// <inheritdoc/>
    public Task TransformAsync(OpenApiSchema schema, OpenApiSchemaTransformerContext context, CancellationToken cancellationToken)
    {
        if (!context.JsonTypeInfo.Type.IsAssignableTo(typeof(LookupRequest)))
            return Task.CompletedTask;

        var exampleData = new
        {
            parameters = new[]
            {
                new {
                    entityName = "User",
                    requestedPropertyNames = new[] { "Name" },
                    filtering = new
                    {
                        Criterias = new[]
                        {
                            new {
                                FilterBy = "Name",
                                Value = "Buğra",
                                OtherValue = (object)null,
                                Type = FilterType.EqualTo
                            }
                        }
                    },
                    sorting = new
                    {
                        SortBy = "Id",
                        Type = SortType.Asc
                    }
                }
            }
        };

        schema.Example = JsonSerializer.SerializeToNode(exampleData, _jsonSerializerOptions);

        return Task.CompletedTask;
    }
}
