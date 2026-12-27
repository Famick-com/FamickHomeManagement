using Famick.HomeManagement.Domain.Enums;

namespace Famick.HomeManagement.UI.Services;

/// <summary>
/// Where a contact added from the Contacts page goes: a household or business the household already
/// has, or a new one by name, which the contact page creates when the person is saved.
/// </summary>
public sealed record NewContactPlacement(Guid? GroupId, ContactType NewGroupType, string? NewGroupName)
{
    public const string NewGroupQuery = "newGroup";
    public const string NewGroupTypeQuery = "groupType";

    /// <summary>The server's limit on a household or business name.</summary>
    public const int MaxNameLength = 200;

    /// <summary>
    /// The new household or business a new-contact link names, or null: only the two types, and a name
    /// the server would take. A link can't make the page create something odd.
    /// </summary>
    public static (ContactType Type, string Name)? NewGroupFrom(string? name, string? type)
    {
        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > MaxNameLength) return null;

        return type switch
        {
            nameof(ContactType.Household) or null or "" => (ContactType.Household, trimmed),
            nameof(ContactType.Business) => (ContactType.Business, trimmed),
            _ => null
        };
    }

    public static NewContactPlacement In(Guid groupId) => new(groupId, ContactType.Household, null);

    public static NewContactPlacement InNew(ContactType type, string name) => new(null, type, name);

    /// <summary>The new-contact page, told where the person goes.</summary>
    public string Route => GroupId is { } id
        ? $"/contacts/new?groupId={id}"
        : $"/contacts/new?{NewGroupQuery}={Uri.EscapeDataString(NewGroupName ?? string.Empty)}&{NewGroupTypeQuery}={NewGroupType}";
}
