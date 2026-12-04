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
}
