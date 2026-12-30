using ModelContextProtocol;

namespace Famick.HomeManagement.Mcp.Tools;

/// <summary>
/// Keeps answers short enough for an assistant to read. A tool that leaves something out also says
/// how many there were, so the assistant doesn't take a part for the whole.
/// </summary>
internal static class ToolLimits
{
    public const int MaxResults = 100;
    public const int MaxSearchResults = 25;
    public const int MaxDaysAhead = 90;

    public const string TotalDescription = "How many there are. If it's more than were returned, the rest were left out.";
    public const string DaysDescription = "How many days after today to look ahead: 0 is today only, 90 the most.";

    private const int MaxQueryLength = 200;

    /// <summary>Text to search for, or null when there is none.</summary>
    public static string? Query(string? query)
    {
        var text = query?.Trim();
        if (text?.Length > MaxQueryLength)
        {
            throw new McpException($"Search for at most {MaxQueryLength} characters.");
        }
        return string.IsNullOrEmpty(text) ? null : text;
    }

    public static int Days(int days) => Math.Clamp(days, 0, MaxDaysAhead);

    /// <summary>An amount without the trailing zeros the database keeps: 2, not 2.0000.</summary>
    public static decimal Tidy(decimal amount) => amount / 1.0000000000000000000000000000m;
}
