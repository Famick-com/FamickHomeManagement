namespace Famick.HomeManagement.Core.DTOs.Devices;

/// <summary>
/// A device waiting for a member to approve it.
/// </summary>
public class PendingDeviceDto
{
    /// <summary>Formatted <c>XXXX-XXXX</c>.</summary>
    public string UserCode { get; set; } = string.Empty;

    public string DeviceName { get; set; } = string.Empty;

    public DateTime ExpiresAt { get; set; }

    /// <summary>When the device started its sign-in.</summary>
    public DateTime RequestedAt { get; set; }

    /// <summary>
    /// Whether the device started from the network the member is on now. False is the case worth
    /// warning about: a code sent by someone else, for a TV that isn't in front of them. Null when
    /// either address is unknown.
    /// </summary>
    public bool? SameNetwork { get; set; }
}
