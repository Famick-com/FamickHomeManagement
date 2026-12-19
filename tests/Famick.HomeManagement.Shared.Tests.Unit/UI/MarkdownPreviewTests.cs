using Famick.HomeManagement.UI.Services;
using FluentAssertions;

namespace Famick.HomeManagement.Shared.Tests.Unit.UI;

/// <summary>
/// The storage bin list shows each description's first line as text, without its Markdown (#310).
/// </summary>
public class MarkdownPreviewTests
{
    [Theory]
    [InlineData("**Holiday Decorations**", "Holiday Decorations")]
    [InlineData("# Tools", "Tools")]
    [InlineData("- Ornaments", "Ornaments")]
    [InlineData("1. Lights", "1. Lights")]
    [InlineData("2) Extension cords", "2) Extension cords")]
    [InlineData("10. **Lights**", "10. Lights")]
    [InlineData("* Ornaments", "Ornaments")]
    [InlineData("_Fragile_ glass ornaments", "Fragile glass ornaments")]
    [InlineData("See the [manual](https://example.com/manual)", "See the manual")]
    [InlineData("`AA` batteries", "AA batteries")]
    [InlineData("2 \\* 3 extension cords", "2 * 3 extension cords")]
    [InlineData("Winter coats", "Winter coats")]
    [InlineData("  ", "")]
    [InlineData(null, "")]
    public void A_preview_reads_as_text(string? markdown, string text) =>
        MarkdownPreview.PlainText(markdown).Should().Be(text);

    [Fact]
    public void Html_is_shown_as_written_not_run() =>
        MarkdownPreview.PlainText("<b>Tools</b>").Should().Be("<b>Tools</b>");
}
