using System.Text.RegularExpressions;
using Markdig;
using Markdig.Renderers;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Famick.HomeManagement.UI.Services;

/// <summary>
/// A piece of Markdown as a reader sees it, for one-line previews such as a storage bin's
/// description in the bin list (#310).
/// </summary>
public static class MarkdownPreview
{
    // Precise locations give each inline its place in the text, which says whether a marker
    // touches a word.
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .DisableHtml()
        .UsePreciseSourceLocation()
        .Build();

    // A preview is one line; older descriptions have no length limit, and Markdig gives up on
    // deep nesting ("[[[[…", "*****…a…*****") by throwing.
    private const int MaxLength = 500;

    // "1. " or "2) " at the start, which Markdown reads as a numbered list.
    private static readonly Regex LeadingNumber = new(@"^(\s*\d+)([.)])", RegexOptions.Compiled);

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
        if (markdown.Length > MaxLength) markdown = markdown[..MaxLength];

        try
        {
            return OneLine(Render(LeadingNumber.Replace(markdown, @"$1\$2")));
        }
        catch (ArgumentException)
        {
            return OneLine(markdown);
        }
    }

    private static string Render(string source)
    {
        var document = Markdig.Markdown.Parse(source, Pipeline);
        foreach (var marker in document.Descendants<LiteralInline>().Where(l => IsUnclosedEmphasis(l, source)).ToList())
            marker.Remove();

        // As Markdown.ToPlainText renders.
        var writer = new StringWriter();
        var renderer = new HtmlRenderer(writer)
        {
            EnableHtmlForBlock = false,
            EnableHtmlForInline = false,
            EnableHtmlEscape = false,
        };
        Pipeline.Setup(renderer);
        renderer.Render(document);
        return writer.ToString();
    }

    private static string OneLine(string text) =>
        string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>
    /// A run of two or more "*" or "_" Markdig found no partner for, opening or closing
    /// something: space on one side only, or a letter or digit on one side only. The preview is
    /// a description's first line, so "**Holiday" and "**(Holiday" arrive without the
    /// "Decorations**" that closes them on the next line. Code ("`__init__`"), escapes ("\*\*"),
    /// a single "*" or "_" ("Rack*", "SKU_"), and markers inside a word ("2**3"), standing alone
    /// ("2 ** 3") or between punctuation ("(**)") are text.
    /// </summary>
    private static bool IsUnclosedEmphasis(LiteralInline literal, string source)
    {
        var content = literal.Content;
        if (literal.IsFirstCharacterEscaped || content.Length < 2) return false;

        var marker = content.Text[content.Start];
        if (marker is not ('*' or '_')) return false;
        for (var i = content.Start; i <= content.End; i++)
            if (content.Text[i] != marker) return false;

        char? before = literal.Span.Start > 0 ? source[literal.Span.Start - 1] : null;
        char? after = literal.Span.End + 1 < source.Length ? source[literal.Span.End + 1] : null;
        return IsSpace(before) != IsSpace(after) || IsWord(before) != IsWord(after);

        static bool IsSpace(char? c) => c is null || char.IsWhiteSpace(c.Value);
        static bool IsWord(char? c) => c is { } ch && char.IsLetterOrDigit(ch);
    }
}
