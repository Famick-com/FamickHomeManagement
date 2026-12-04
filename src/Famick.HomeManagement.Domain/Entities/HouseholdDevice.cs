using Famick.HomeManagement.Domain.Interfaces;

namespace Famick.HomeManagement.Domain.Entities;

/// <summary>
/// A device signed in to the household rather than as a person, such as an Apple TV showing the
/// household dashboard. It is approved once by a member through the device-code flow and keeps
/// its credential until someone revokes it, which deletes the row.
/// </summary>
public class HouseholdDevice : BaseEntity, ITenantEntity
{
    public Guid TenantId { get; set; }

    /// <summary>
    /// What the household calls it, such as "Living room TV".
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// SHA-256 of the device's credential, as lowercase hex. The credential itself is handed to
    /// the device once and never stored.
    /// </summary>
    public string TokenHash { get; set; } = string.Empty;

    /// <summary>
    /// The member who approved it. Null once that member's account is gone.
    /// </summary>
    public Guid? ApprovedByUserId { get; set; }

    /// <summary>
    /// When the device last made a request, to within a few minutes.
    /// </summary>
    public DateTime? LastUsedAt { get; set; }

    #region Navigation Properties

    public virtual User? ApprovedByUser { get; set; }

    #endregion
}
