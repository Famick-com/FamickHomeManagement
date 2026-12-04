namespace Famick.HomeManagement.Core.DTOs.Devices;

public class ApproveDeviceRequest
{
    /// <summary>As shown on the device; case, spaces and the hyphen don't matter.</summary>
    public string UserCode { get; set; } = string.Empty;

    /// <summary>A name for the device. Keeps the one it asked for when empty.</summary>
    public string? Name { get; set; }
}
