namespace Famick.HomeManagement.Core.DTOs.Devices;

/// <summary>
/// A device signed in to the household.
/// </summary>
public class HouseholdDeviceDto
{
    public Guid Id { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary>The approving member's name, or null once their account is gone.</summary>
    public string? ApprovedBy { get; set; }

    public DateTime CreatedAt { get; set; }

    /// <summary>To within a few minutes. Null until the device first uses its credential.</summary>
    public DateTime? LastUsedAt { get; set; }

    /// <summary>
    /// Unused for longer than <c>HouseholdDeviceService.InactivityLimit</c>, so its credential no
    /// longer works. The device needs a new code to sign in again.
    /// </summary>
    public bool IsExpired { get; set; }
}
