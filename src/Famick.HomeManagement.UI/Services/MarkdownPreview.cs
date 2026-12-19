using System.Text.RegularExpressions;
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

    // "1. " or "2) " at the start, which Markdown reads as a numbered list.
    private static readonly Regex LeadingNumber = new(@"^(\s*\d+)([.)])", RegexOptions.Compiled);

    // "**" or "__" left at a word's edge with no partner: the preview is a description's first
    // line, so "**Holiday" arrives without the "Decorations**" that closes it on the next line.
    // A single "*" or "_" stays, since people type those ("Rack*", "SKU_", "\*important").
    private static readonly Regex UnclosedEmphasis = new(@"(?<=^|\s)(\*{2,}|_{2,})(?=\S)|(?<=\S)(\*{2,}|_{2,})(?=\s|$)", RegexOptions.Compiled);

    /// <summary>
    /// The text without its Markdown, on one line: "**Holiday Decorations**" becomes
    /// "Holiday Decorations", "# Tools" becomes "Tools", "[Manual](https://…)" becomes "Manual".
    /// A leading number stays, "1. Lights" reads "1. Lights": the bin preview arrives with a
    /// heading's "#" already removed, so the number may be the heading's own text. Emphasis cut
    /// off at the line's end is dropped too: "**Holiday" reads "Holiday".
    /// </summary>
    public static string PlainText(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return string.Empty;

        var text = Markdown.ToPlainText(LeadingNumber.Replace(markdown, @"$1\$2"), Pipeline);
        text = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return UnclosedEmphasis.Replace(text, string.Empty);
    }
}
