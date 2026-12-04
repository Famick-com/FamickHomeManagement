using Microsoft.AspNetCore.Http;

namespace Famick.HomeManagement.Web.Shared.Authentication;

/// <summary>
/// Refuses a household device everything not marked <see cref="AllowHouseholdDeviceAttribute"/>,
/// anonymous endpoints included. Runs after authentication and routing, so it knows both who is
/// asking and which endpoint they asked for.
/// </summary>
public class HouseholdDeviceGateMiddleware
{
    private readonly RequestDelegate _next;

    public HouseholdDeviceGateMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (context.User.IsHouseholdDevice()
            && context.GetEndpoint()?.Metadata.GetMetadata<AllowHouseholdDeviceAttribute>() is null)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { error_message = "Household devices can't use this." });
            return;
        }

        await _next(context);
    }
}
