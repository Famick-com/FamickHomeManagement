using System.Security.Claims;
using Famick.HomeManagement.Infrastructure.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Famick.HomeManagement.Web.Shared.Authentication;

/// <summary>
/// Wires household device credentials into a host's authentication. A host needs all three:
/// <list type="number">
/// <item><see cref="AddHouseholdDevice"/> on its <c>AddAuthentication(...)</c> chain;</item>
/// <item><see cref="SelectScheme"/> as its JWT bearer scheme's <c>ForwardDefaultSelector</c>, so a
/// device credential is handed to this scheme instead of failing JWT validation;</item>
/// <item><see cref="UseHouseholdDeviceGate"/> straight after <c>UseAuthentication()</c>. Without
/// it a device credential would open every endpoint a member can call.</item>
/// </list>
/// </summary>
public static class HouseholdDeviceAuthenticationExtensions
{
    public static AuthenticationBuilder AddHouseholdDevice(this AuthenticationBuilder builder)
        => builder.AddScheme<AuthenticationSchemeOptions, HouseholdDeviceAuthenticationHandler>(
            HouseholdDeviceAuthenticationDefaults.AuthenticationScheme,
            displayName: null,
            configureOptions: _ => { });

    /// <summary>
    /// The household device scheme when the request's bearer token is a device credential,
    /// otherwise null, which leaves the request with the scheme doing the asking.
    /// </summary>
    public static string? SelectScheme(HttpContext context)
        => ReadCredential(context.Request) is null ? null : HouseholdDeviceAuthenticationDefaults.AuthenticationScheme;

    public static IApplicationBuilder UseHouseholdDeviceGate(this IApplicationBuilder app)
        => app.UseMiddleware<HouseholdDeviceGateMiddleware>();

    public static bool IsHouseholdDevice(this ClaimsPrincipal user)
        => user.HasClaim(
            HouseholdDeviceAuthenticationDefaults.CredentialTypeClaim,
            HouseholdDeviceAuthenticationDefaults.CredentialType);

    /// <summary>
    /// The bearer token when it is a household device credential, recognised by its prefix.
    /// </summary>
    internal static string? ReadCredential(HttpRequest request)
    {
        const string bearer = "Bearer ";
        var header = request.Headers.Authorization.ToString();
        if (!header.StartsWith(bearer, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var token = header[bearer.Length..].Trim();
        return token.StartsWith(HouseholdDeviceService.CredentialPrefix, StringComparison.Ordinal) ? token : null;
    }
}
