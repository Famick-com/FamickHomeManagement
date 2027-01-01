namespace Famick.HomeManagement.Core.DTOs.Mcp;

/// <summary>
/// What the caller can connect an AI assistant to here, and what stands in the way.
/// </summary>
public class McpSetupDto
{
    /// <summary>Whether AI assistants are switched on. While they aren't, nothing else is filled in.</summary>
    public bool Enabled { get; set; }

    /// <summary>Whether the household's plan includes them. Always true on a self-hosted server.</summary>
    public bool PlanIncluded { get; set; }

    /// <summary>Whether the caller's role lets an assistant of theirs make changes.</summary>
    public bool MayAllowWrite { get; set; }

    /// <summary>
    /// The address assistants connect to over the internet, where they can have the member sign in.
    /// Null when the server has no public https address: then only an app that reaches it the way
    /// the caller does can connect, with a token.
    /// </summary>
    public string? PublicAddress { get; set; }
}
