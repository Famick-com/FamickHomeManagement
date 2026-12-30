namespace Famick.HomeManagement.Mcp;

public class McpOptions
{
    public const string SectionName = "Mcp";

    /// <summary>
    /// Requests one credential may keep making each minute, and how many it may make in one burst
    /// before that applies. An assistant sends several for each question, so this is well above
    /// what a conversation needs and well below what a runaway loop does.
    /// </summary>
    public int RequestsPerMinute { get; set; } = 60;
}
