using Markdig;

namespace Famick.HomeManagement.UI.Services;

/// <summary>
/// A piece of Markdown as a reader sees it, for one-line previews such as a storage bin's
/// description in the bin list (#310).
/// </summary>
public static class MarkdownPreview
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .DisableHtml()
        .Build();

    /// <summary>
    /// The text without its Markdown, on one line: "**Holiday Decorations**" becomes
    /// "Holiday Decorations", "# Tools" becomes "Tools", "[Manual](https://…)" becomes "Manual".
    /// </summary>
    public static string PlainText(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return string.Empty;

        var text = Markdown.ToPlainText(markdown, Pipeline);
        return string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }
}
