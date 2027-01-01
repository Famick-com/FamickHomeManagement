namespace Famick.HomeManagement.UI.Services;

/// <summary>
/// What a member pastes into an app to connect it with a token.
/// </summary>
public static class AssistantSetup
{
    /// <summary>Stands in for the token, which is shown only when it's created.</summary>
    public const string TokenPlaceholder = "YOUR_TOKEN";

    /// <summary>One line, quoted so that it works in every common shell.</summary>
    public static string ClaudeCodeCommand(string address, string token) =>
        $"claude mcp add --transport http famick --scope user {address} --header \"Authorization: Bearer {token}\"";

    /// <summary>The <c>mcpServers</c> entry most other apps read.</summary>
    public static string JsonConfig(string address, string token) =>
        $$"""
        {
          "mcpServers": {
            "famick": {
              "type": "http",
              "url": "{{address}}",
              "headers": {
                "Authorization": "Bearer {{token}}"
              }
            }
          }
        }
        """.ReplaceLineEndings("\n");
}
