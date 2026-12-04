using System.Security.Claims;
using System.Text.Encodings.Web;
using Famick.HomeManagement.Core.Interfaces;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Famick.HomeManagement.Web.Shared.Authentication;

/// <summary>
/// Signs in a request that carries a household device credential as its bearer token.
/// </summary>
/// <remarks>
/// The credential is looked up on every request rather than trusted until it expires, so revoking
/// a device takes effect on its next request. The principal carries the household's
/// <c>tenant_id</c>, the Editor role and no <c>sub</c>; what it may call is limited separately
/// by <see cref="HouseholdDeviceGateMiddleware"/>.
/// </remarks>
public class HouseholdDeviceAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    private readonly IHouseholdDeviceService _devices;

    public HouseholdDeviceAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        IHouseholdDeviceService devices)
        : base(options, logger, encoder)
    {
        _devices = devices;
    }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var credential = HouseholdDeviceAuthenticationExtensions.ReadCredential(Request);
        if (credential is null)
        {
            return AuthenticateResult.NoResult();
        }

        var device = await _devices.AuthenticateAsync(credential, Context.RequestAborted);
        if (device is null)
        {
            return AuthenticateResult.Fail("Unknown or revoked household device credential.");
        }

        var identity = new ClaimsIdentity(
            [
                new Claim(HouseholdDeviceAuthenticationDefaults.CredentialTypeClaim, HouseholdDeviceAuthenticationDefaults.CredentialType),
                new Claim(HouseholdDeviceAuthenticationDefaults.DeviceIdClaim, device.Id.ToString()),
                new Claim("tenant_id", device.TenantId.ToString()),
                new Claim("name", device.Name),
                // The writes a device may make (checking off and adding shopping items) require the
                // Editor role. Only a member who could make them can approve a device, and the gate
                // keeps the role from reaching anything off the allowlist.
                new Claim("role", "Editor"),
            ],
            Scheme.Name,
            nameType: "name",
            roleType: "role");

        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
    }
}
