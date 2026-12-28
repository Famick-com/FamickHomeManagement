using Famick.HomeManagement.Domain.Entities;

namespace Famick.HomeManagement.Core.Helpers;

/// <summary>
/// Reads who a chore is assigned to. A chore is unassigned, assigned to one member
/// ("specific-user"), rotated between several ("round-robin"), or shared by several ("shared"):
/// all of them are reminded, and whoever does it marks it done for everyone. A shared chore has
/// no next assignee.
/// </summary>
public static class ChoreAssignees
{
    /// <summary>
    /// The most members a rotation or a shared chore can list.
    /// </summary>
    public const int MaxListedUsers = 100;

    /// <summary>
    /// The user ids in a rotation's or a shared chore's config, in the order it lists them: a JSON
    /// array, as the apps send, or a comma-separated list. Anything that isn't an id is skipped.
    /// </summary>
    public static List<Guid> ParseUserIds(string? config)
    {
        if (string.IsNullOrWhiteSpace(config))
            return new List<Guid>();

        // Try to parse as JSON array first (from UI), then fall back to CSV
        config = config.Trim();
        if (config.StartsWith("["))
        {
            try
            {
                var guids = System.Text.Json.JsonSerializer.Deserialize<List<Guid>>(config);
                return guids ?? new List<Guid>();
            }
            catch
            {
                // Fall through to CSV parsing
            }
        }

        // CSV format: "guid1,guid2,guid3"
        return config.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => Guid.TryParse(s.Trim(), out var guid) ? guid : (Guid?)null)
            .Where(g => g.HasValue)
            .Select(g => g!.Value)
            .ToList();
    }

    /// <summary>
    /// The members a shared chore is assigned to, in the order it lists them. Empty for any other
    /// chore.
    /// </summary>
    public static List<Guid> SharedMembers(Chore chore) =>
        chore.AssignmentType == "shared"
            ? ParseUserIds(chore.AssignmentConfig)
            : new List<Guid>();

    /// <summary>
    /// Whether <paramref name="userId"/> is reminded of a chore: each member of a shared chore who
    /// is still an active user, the next assignee of any other, and everyone when it has neither.
    /// A shared chore none of whose members is still active is treated as unassigned, so it isn't
    /// left reminding nobody.
    /// </summary>
    /// <param name="activeUserIds">The household's active users.</param>
    public static bool Reminds(Chore chore, Guid userId, IReadOnlySet<Guid> activeUserIds)
    {
        var members = SharedMembers(chore).Where(activeUserIds.Contains).ToList();
        if (members.Count > 0)
            return members.Contains(userId);

        return chore.NextExecutionAssignedToUserId is not { } assignee || assignee == userId;
    }
}
