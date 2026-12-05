using System.Net;
using Famick.HomeManagement.Core.DTOs.Devices;

namespace Famick.HomeManagement.Core.Interfaces;

/// <summary>
/// Signs devices in to a household with the device-code flow (RFC 8628) and keeps track of them
/// afterwards.
/// <para>
/// A device starts a sign-in and shows its user code; a signed-in member approves the code; the
/// device's next poll gets a credential. The credential belongs to the household, not to the
/// member who approved it, and lasts until someone revokes the device.
/// </para>
/// </summary>
public interface IHouseholdDeviceService
{
    /// <summary>
    /// Starts a sign-in. <paramref name="verificationUri"/> is the absolute URL of the page where
    /// members approve devices.
    /// </summary>
    Task<DeviceCodeResponse> StartAsync(
        string? deviceName, string verificationUri, IPAddress? requestedFrom = null, CancellationToken cancellationToken = default);

    /// <summary>The sign-in waiting on this user code, or null if there is none.</summary>
    Task<PendingDeviceDto?> GetPendingAsync(string userCode, IPAddress? askedFrom = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Approves a waiting sign-in for <paramref name="tenantId"/>, and tells the household's Admins
    /// with a link to its devices built on <paramref name="baseUrl"/>.
    /// </summary>
    Task<DeviceApprovalResult> ApproveAsync(
        string userCode, Guid tenantId, Guid userId, string? name, string baseUrl, CancellationToken cancellationToken = default);

    /// <summary>Refuses a waiting sign-in. Returns false when the code is unknown, expired or already answered.</summary>
    Task<bool> DenyAsync(string userCode, CancellationToken cancellationToken = default);

    /// <summary>
    /// Answers a device's poll: its credential once approved, otherwise the RFC 8628 error to send.
    /// An approval can be redeemed once.
    /// </summary>
    Task<DeviceTokenResult> RedeemAsync(string deviceCode, CancellationToken cancellationToken = default);

    /// <summary>
    /// Looks up the device holding <paramref name="credential"/>, or null when it has been revoked
    /// or its household is inactive. Records when the device was last used.
    /// </summary>
    Task<AuthenticatedHouseholdDevice?> AuthenticateAsync(string credential, CancellationToken cancellationToken = default);

    /// <summary>The current household's devices, most recently approved first.</summary>
    Task<List<HouseholdDeviceDto>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Renames one of the current household's devices. Null when there is no such device; throws
    /// <see cref="ArgumentException"/> when nothing is left of the name once it is cleaned.
    /// </summary>
    Task<HouseholdDeviceDto?> RenameAsync(Guid id, string name, CancellationToken cancellationToken = default);

    /// <summary>
    /// Revokes one of the current household's devices; its next request is refused. Returns false
    /// when there is no such device.
    /// </summary>
    Task<bool> RevokeAsync(Guid id, CancellationToken cancellationToken = default);
}

/// <summary>Either a credential or the RFC 8628 error code explaining why there isn't one.</summary>
public sealed record DeviceTokenResult(DeviceTokenResponse? Token, string? Error)
{
    public static DeviceTokenResult Issued(DeviceTokenResponse token) => new(token, null);
    public static DeviceTokenResult Refused(string error) => new(null, error);
}

public sealed record AuthenticatedHouseholdDevice(Guid Id, Guid TenantId, string Name);

public enum DeviceApprovalResult
{
    Approved,

    /// <summary>The code is unknown, expired or already answered.</summary>
    NotWaiting,

    /// <summary>The household already has <c>HouseholdDeviceService.MaxDevicesPerHousehold</c> devices.</summary>
    HouseholdFull
}
