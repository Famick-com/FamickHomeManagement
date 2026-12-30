namespace Famick.HomeManagement.Core.DTOs.OAuth;

/// <summary>
/// An assistant waiting for the signed-in member to let it connect to their household.
/// </summary>
public class PendingConnectionDto
{
    /// <summary>What the assistant calls itself. Nothing proves it.</summary>
    public string ClientName { get; set; } = string.Empty;

    /// <summary>
    /// Where the answer goes, without the path: <c>https://assistant.example</c>. This is what tells
    /// one assistant from another using its name.
    /// </summary>
    public string ReturnsTo { get; set; } = string.Empty;

    /// <summary>The answer goes to an app on the member's own device rather than to a website.</summary>
    public bool ReturnsToThisDevice { get; set; }

    public string HouseholdName { get; set; } = string.Empty;

    /// <summary>The assistant asked to make changes, or left what it wants open.</summary>
    public bool WriteRequested { get; set; }

    /// <summary>The member's role lets them allow changes.</summary>
    public bool MayAllowWrite { get; set; }

    /// <summary>Start with read only chosen, whatever was asked for.</summary>
    public bool ReadOnlyByDefault { get; set; }

    /// <summary>The household's plan includes assistants. Always true when self-hosted.</summary>
    public bool PlanIncluded { get; set; }

    public DateTime ExpiresAt { get; set; }
}
