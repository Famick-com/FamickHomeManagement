namespace Famick.HomeManagement.Core.Interfaces;

/// <summary>
/// Device sign-ins that have started but not finished: the code a device polls with and the
/// code a member types to approve it.
/// <para>
/// Changes are compare-and-swap. <see cref="TryReplaceAsync"/> and <see cref="TryRemoveAsync"/>
/// succeed only while the stored value still equals the one the caller read, so an approval can
/// be redeemed exactly once even when a device polls twice at the same moment. A host that runs
/// several instances registers a shared store, or a code issued on one instance could not be
/// approved on another.
/// </para>
/// </summary>
public interface IDeviceAuthorizationStore
{
    /// <summary>
    /// Stores a new sign-in until <see cref="DeviceAuthorization.ExpiresAt"/>. Returns false when
    /// its user code is already in use or the store is full.
    /// </summary>
    Task<bool> TryAddAsync(DeviceAuthorization authorization, CancellationToken cancellationToken = default);

    /// <summary>Returns the sign-in with this user code, or null when it is unknown or expired.</summary>
    Task<DeviceAuthorization?> FindByUserCodeAsync(string userCode, CancellationToken cancellationToken = default);

    /// <summary>Returns the sign-in with this device code hash, or null when it is unknown or expired.</summary>
    Task<DeviceAuthorization?> FindByDeviceCodeHashAsync(string deviceCodeHash, CancellationToken cancellationToken = default);

    /// <summary>Replaces <paramref name="current"/> with <paramref name="updated"/> if it is still what is stored.</summary>
    Task<bool> TryReplaceAsync(DeviceAuthorization current, DeviceAuthorization updated, CancellationToken cancellationToken = default);

    /// <summary>Removes <paramref name="current"/> if it is still what is stored. Only one caller gets true.</summary>
    Task<bool> TryRemoveAsync(DeviceAuthorization current, CancellationToken cancellationToken = default);
}

public enum DeviceAuthorizationStatus
{
    Pending,
    Approved,
    Denied
}

/// <summary>
/// One device sign-in in progress. Equality is by value, which is what the store's
/// compare-and-swap compares.
/// </summary>
/// <param name="DeviceCodeHash">SHA-256 of the device code; the code itself is never stored.</param>
/// <param name="UserCode">The code a member types, normalized: eight letters, no separator.</param>
/// <param name="DeviceName">The name the device asked for, or the one the approving member gave it.</param>
/// <param name="ExpiresAt">When the codes stop working.</param>
/// <param name="IntervalSeconds">How long the device must wait between polls.</param>
/// <param name="LastPolledAt">When the device last polled.</param>
/// <param name="Status">Whether a member has answered yet.</param>
/// <param name="TenantId">The household that approved it.</param>
/// <param name="ApprovedByUserId">The member who approved it.</param>
/// <param name="ApprovedAt">When they approved it.</param>
/// <param name="RequestedFromNetwork">
/// The network the device started from, as <c>HouseholdDeviceService.NetworkOf</c> describes it,
/// so the approving member can be told when they are not on it. Not the address itself.
/// </param>
public sealed record DeviceAuthorization(
    string DeviceCodeHash,
    string UserCode,
    string DeviceName,
    DateTime ExpiresAt,
    int IntervalSeconds,
    DateTime? LastPolledAt = null,
    DeviceAuthorizationStatus Status = DeviceAuthorizationStatus.Pending,
    Guid? TenantId = null,
    Guid? ApprovedByUserId = null,
    DateTime? ApprovedAt = null,
    string? RequestedFromNetwork = null);
