using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.AspNetCore.Mvc.ApiExplorer;

namespace Famick.HomeManagement.Web.Shared.OpenApi;

/// <summary>
/// The schema and operation ids the OpenAPI document is generated with, shared by every host that
/// serves the API so their documents name things the same way.
/// </summary>
public static class OpenApiIds
{
    private static readonly ConcurrentDictionary<Assembly, HashSet<string>> AmbiguousNames = new();

    /// <summary>
    /// Wraps Swashbuckle's schema id selector so ids stay unique when two DTOs share a class name.
    /// </summary>
    /// <remarks>
    /// Swashbuckle names a schema after its class, so <c>DTOs.Recipes.AddToShoppingListRequest</c> and
    /// <c>DTOs.ShoppingLists.AddToShoppingListRequest</c> both want <c>AddToShoppingListRequest</c>,
    /// and the whole document fails to generate. A name that is ambiguous within its assembly gets the
    /// last segment of its namespace in front (<c>RecipesAddToShoppingListRequest</c>); every other
    /// schema keeps the id it always had. Both colliding types are prefixed, which keeps the ids
    /// independent of the order Swashbuckle meets them in. Pass the selector already configured:
    /// <c>options.CustomSchemaIds(OpenApiIds.DisambiguateSchemaIds(options.SchemaGeneratorOptions.SchemaIdSelector))</c>.
    /// </remarks>
    public static Func<Type, string> DisambiguateSchemaIds(Func<Type, string> inner) => type =>
    {
        var id = inner(type);
        if (type.IsGenericType || type.Namespace is null || !IsAmbiguous(type))
        {
            return id;
        }

        var lastSegment = type.Namespace[(type.Namespace.LastIndexOf('.') + 1)..];
        return lastSegment + id;
    };

    /// <summary>
    /// <c>{Controller}_{Action}</c>, e.g. <c>Products_GetLowStock</c>.
    /// </summary>
    /// <remarks>
    /// Generated clients name their methods from the operation id, and Swashbuckle leaves it out
    /// unless an endpoint has a name. Controller and action are stable across releases in a way a
    /// route is not, so a client regenerated after a route change keeps its method names.
    /// </remarks>
    public static string? OperationId(ApiDescription api) =>
        api.ActionDescriptor.RouteValues.TryGetValue("controller", out var controller)
        && api.ActionDescriptor.RouteValues.TryGetValue("action", out var action)
            ? $"{controller}_{action}"
            : null;

    private static bool IsAmbiguous(Type type) =>
        AmbiguousNames.GetOrAdd(type.Assembly, assembly => assembly.GetExportedTypes()
                .Where(t => !t.IsNested)
                .GroupBy(t => t.Name)
                .Where(g => g.Count() > 1)
                .Select(g => g.Key)
                .ToHashSet())
            .Contains(type.Name);
}
