using Famick.HomeManagement.Domain.Interfaces;

namespace Famick.HomeManagement.Domain.Entities;

/// <summary>
/// One change an AI assistant made to the household, so its member can see what it has been doing.
/// Which record, not what it says: the record itself has that.
/// </summary>
public class McpChange : BaseEntity, ITenantEntity
{
    public Guid TenantId { get; set; }

    /// <summary>The member the assistant acted as. The entry goes when their account does.</summary>
    public Guid UserId { get; set; }

    /// <summary>
    /// The credential it used: an access token, or a connection the member approved. Not a foreign
    /// key, since it can be either.
    /// </summary>
    public Guid CredentialId { get; set; }

    /// <summary>The tool it called, such as <c>complete_chore</c>.</summary>
    public string Tool { get; set; } = string.Empty;

    /// <summary>The kind of record changed, such as <c>Chore</c>.</summary>
    public string RecordType { get; set; } = string.Empty;

    /// <summary>The record changed, which may have been deleted since.</summary>
    public Guid RecordId { get; set; }

    #region Navigation Properties

    public virtual User User { get; set; } = null!;

    #endregion
}
