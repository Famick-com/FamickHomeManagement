using Famick.HomeManagement.Web.Shared.Controllers.v1;
using Famick.HomeManagement.Web.Shared.OpenApi;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.Swagger;

namespace Famick.HomeManagement.Shared.Tests.Unit.OpenApi;

/// <summary>
/// The OpenAPI document is generated from the shared controllers. It used to fail outright, first on
/// a <c>[FromForm] IFormFile</c> parameter and then on two DTOs named
/// <c>AddToShoppingListRequest</c>, and nothing noticed because only <c>/swagger</c> in Development
/// builds it. Generating it here needs controller metadata only, not a database.
/// </summary>
public class OpenApiDocumentTests
{
    private static readonly Lazy<OpenApiDocument> Document = new(Generate);

    [Fact]
    public void Document_generates_for_the_shared_controllers()
    {
        Document.Value.Paths.Should().ContainKey("/api/v1/products/low-stock");
    }

    [Fact]
    public void Dtos_sharing_a_class_name_get_distinct_schema_ids()
    {
        Document.Value.Components!.Schemas!.Keys.Should()
            .Contain(["RecipesAddToShoppingListRequest", "ShoppingListsAddToShoppingListRequest"])
            .And.NotContain("AddToShoppingListRequest");
    }

    [Fact]
    public void Unambiguous_schemas_keep_their_class_name()
    {
        Document.Value.Components!.Schemas!.Keys.Should().Contain("ProductDto");
    }

    [Fact]
    public void Every_operation_has_a_unique_controller_and_action_id()
    {
        var ids = Document.Value.Paths
            .SelectMany(path => path.Value.Operations!.Values)
            .Select(operation => operation.OperationId)
            .ToList();

        ids.Should().NotContainNulls().And.OnlyHaveUniqueItems();
        Document.Value.Paths["/api/v1/products/low-stock"].Operations!.Values.Single().OperationId
            .Should().Be("Products_GetLowStock");
    }

    private static OpenApiDocument Generate()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddControllers().AddApplicationPart(typeof(ProductsController).Assembly);
        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddSwaggerGen(options =>
        {
            options.SwaggerDoc("v1", new OpenApiInfo { Title = "Famick Home Management API", Version = "v1" });
            options.CustomSchemaIds(OpenApiIds.DisambiguateSchemaIds(options.SchemaGeneratorOptions.SchemaIdSelector));
            options.CustomOperationIds(OpenApiIds.OperationId);
        });

        using var app = builder.Build();
        return app.Services.GetRequiredService<ISwaggerProvider>().GetSwagger("v1");
    }
}
