namespace Famick.HomeManagement.Core.DTOs.StorageBins;

/// <summary>Limits on what a storage bin holds.</summary>
public static class StorageBinLimits
{
    /// <summary>
    /// The longest a bin's description can be. A description is a short note of what's in the bin,
    /// and the apps render it as Markdown, so keeping it short keeps every screen quick (#305).
    /// </summary>
    public const int MaxDescriptionLength = 2056;
}
