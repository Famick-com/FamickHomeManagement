namespace Famick.HomeManagement.Web.Shared.Authentication;

/// <summary>
/// Constants for the household device scheme, which signs in devices that hold a credential from
/// the device-code flow.
/// </summary>
public static class HouseholdDeviceAuthenticationDefaults
{
    /// <summary>
    /// Authentication scheme name registered with ASP.NET Core auth.
    /// </summary>
    public const string AuthenticationScheme = "HouseholdDevice";

    /// <summary>
    /// Claim present on every household device principal, and on no other.
    /// </summary>
    public const string CredentialTypeClaim = "credential_type";

    /// <summary>
    /// Value of <see cref="CredentialTypeClaim"/> for a household device.
    /// </summary>
    public const string CredentialType = "household_device";

    /// <summary>
    /// The device's id. A device principal has no <c>sub</c>: it is not a person.
    /// </summary>
    public const string DeviceIdClaim = "device_id";
}
