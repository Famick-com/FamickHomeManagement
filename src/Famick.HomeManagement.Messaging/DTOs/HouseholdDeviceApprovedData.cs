using Famick.HomeManagement.Core.Interfaces;

namespace Famick.HomeManagement.Messaging.DTOs;

public class HouseholdDeviceApprovedData : IMessageData
{
    /// <summary>The Admin receiving it.</summary>
    public string UserName { get; set; } = string.Empty;
    public string DeviceName { get; set; } = string.Empty;
    public string ApprovedByName { get; set; } = string.Empty;
    public string HouseholdName { get; set; } = string.Empty;
    public string DevicesLink { get; set; } = string.Empty;
}
