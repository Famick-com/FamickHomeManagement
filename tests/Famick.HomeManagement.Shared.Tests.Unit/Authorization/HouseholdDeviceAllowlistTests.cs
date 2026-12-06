using System.Reflection;
using Famick.HomeManagement.Web.Shared;
using Famick.HomeManagement.Web.Shared.Authentication;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;

namespace Famick.HomeManagement.Shared.Tests.Unit.Authorization;

/// <summary>
/// Which endpoints a household device credential may call.
/// </summary>
/// <remarks>
/// Pinned rather than computed, and that is the point. Marking another endpoint
/// <see cref="AllowHouseholdDeviceAttribute"/> fails this test, so opening something to a TV on
/// the couch is a decision someone writes down here, not a side effect of a copied attribute.
/// The TV app's generator config (famick-tvos, <c>openapi-generator-config.yaml</c>) lists the
/// same operations.
/// </remarks>
public class HouseholdDeviceAllowlistTests
{
    private static readonly string[] ReadOnlyVerbs = ["GET", "HEAD", "OPTIONS"];

    /// <summary>Everything a device may call, as <c>VERB route</c>.</summary>
    private static readonly string[] Pinned =
    [
        "GET api/v1/tenant",
        "GET api/v1/calendar/events",
        "GET api/v1/calendar/upcoming",
        "GET api/v1/calendar/members",
        "GET api/v1/contacts",
        "GET api/v1/contacts/{id}",
        "GET api/v1/contacts/groups",
        "GET api/v1/home",
        "GET api/v1/products/low-stock",
        "GET api/v1/shoppinglists",
        "GET api/v1/shoppinglists/{id}",
        "GET api/v1/stock",
        "POST api/v1/shoppinglists/quick-add",
        "POST api/v1/shoppinglists/{id}/items/{itemId}/toggle-purchased",
    ];

    /// <summary>The only changes a device may make: add to a shopping list, and check an item off.</summary>
    private static readonly string[] PinnedWrites =
    [
        "POST api/v1/shoppinglists/quick-add",
        "POST api/v1/shoppinglists/{id}/items/{itemId}/toggle-purchased",
    ];

    private static IEnumerable<MethodInfo> Actions() =>
        typeof(AuthorizationPolicies).Assembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(ControllerBase).IsAssignableFrom(t))
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .Where(m => m.IsDefined(typeof(HttpMethodAttribute), inherit: true));

    private static bool OpenToDevices(MethodInfo action) =>
        action.IsDefined(typeof(AllowHouseholdDeviceAttribute), inherit: true)
        || action.DeclaringType!.IsDefined(typeof(AllowHouseholdDeviceAttribute), inherit: true);

    private static IEnumerable<string> Routes(MethodInfo action)
    {
        // A controller's own [Route] replaces the one ApiControllerBase declares
        var controller = action.DeclaringType!;
        var prefix = (controller.GetCustomAttribute<RouteAttribute>(inherit: false)
            ?? controller.GetCustomAttributes<RouteAttribute>(inherit: true).FirstOrDefault())?.Template ?? "";
        return action.GetCustomAttributes<HttpMethodAttribute>(inherit: true)
            .SelectMany(http => http.HttpMethods.Select(verb =>
                $"{verb} {string.Join('/', new[] { prefix, http.Template ?? "" }.Where(p => p.Length > 0))}"));
    }

    [Fact]
    public void A_device_may_call_exactly_the_pinned_endpoints()
    {
        Actions().Should().HaveCountGreaterThan(100, "the scan has to find the controllers to mean anything");

        Actions().Where(OpenToDevices).SelectMany(Routes)
            .Should().BeEquivalentTo(Pinned,
                "a household device credential sits on a shared TV. Opening an endpoint to it belongs " +
                "in this list, deliberately, and in the TV app's generator config");
    }

    [Fact]
    public void A_device_may_change_nothing_but_the_shopping_list()
    {
        Actions().Where(OpenToDevices).SelectMany(Routes)
            .Where(route => !ReadOnlyVerbs.Contains(route.Split(' ')[0]))
            .Should().BeEquivalentTo(PinnedWrites);
    }

    [Fact]
    public void Devices_are_let_in_one_action_at_a_time()
    {
        // On a controller the attribute would open every action it has, including ones added later.
        typeof(AuthorizationPolicies).Assembly.GetTypes()
            .Where(t => t.IsDefined(typeof(AllowHouseholdDeviceAttribute), inherit: true))
            .Should().BeEmpty();
    }
}
