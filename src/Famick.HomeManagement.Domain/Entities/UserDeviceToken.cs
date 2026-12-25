using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.Domain.Interfaces;

namespace Famick.HomeManagement.Domain.Entities;

/// <summary>
/// Push notification device token registration (cloud only).
/// </summary>
public class UserDeviceToken : BaseEntity, ITenantEntity
{
    public Guid TenantId { get; set; }
    public Guid UserId { get; set; }
    public string Token { get; set; } = string.Empty;
    public DevicePlatform Platform { get; set; }
    public DateTime? LastUsedAt { get; set; }

    /// <summary>
    /// The sign-in session that registered the device: the <see cref="RefreshToken.FamilyId"/> its access
    /// token carried. Signing that session out removes the registration. Null for a registration made
    /// before sessions were recorded, or with a token that carries none.
    /// </summary>
    public Guid? SessionId { get; set; }

    // Navigation
    public User User { get; set; } = null!;
}
