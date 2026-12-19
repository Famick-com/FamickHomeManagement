using Famick.HomeManagement.Core.DTOs.StorageBins;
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
    [InlineData("**Holiday", "Holiday")]
    [InlineData("Holiday **lights", "Holiday lights")]
    [InlineData("Holiday**", "Holiday")]
    [InlineData("__Holiday", "Holiday")]
    [InlineData("**Lights** and **cords", "Lights and cords")]
    [InlineData("2 ** 3 extension cords", "2 ** 3 extension cords")]
    [InlineData("snake_case_names", "snake_case_names")]
    [InlineData("Rack* SKU_ _config.json", "Rack* SKU_ _config.json")]
    [InlineData("\\*important", "*important")]
    [InlineData("\\*\\*Holiday\\*\\*", "**Holiday**")]
    [InlineData("Call `__init__` first", "Call __init__ first")]
    [InlineData("`**Holiday`", "**Holiday")]
    [InlineData("snake__case", "snake__case")]
    [InlineData("2**3 shelves", "2**3 shelves")]
    [InlineData("a**b", "a**b")]
    [InlineData("Lights **Holiday", "Lights Holiday")]
    [InlineData("Holiday** lights", "Holiday lights")]
    [InlineData("(**Holiday", "(Holiday")]
    [InlineData("**(Holiday", "(Holiday")]
    [InlineData("Holiday)** lights", "Holiday) lights")]
    [InlineData("See (**)", "See (**)")]
    [InlineData("Label it \"**\"", "Label it \"**\"")]
    [InlineData("Lights, **Holiday", "Lights, Holiday")]
    [InlineData("a __init__ b", "a init b")]
    [InlineData("1. **Holiday", "1. Holiday")]
    [InlineData("Winter coats", "Winter coats")]
    [InlineData("  ", "")]
    [InlineData(null, "")]
    public void A_preview_reads_as_text(string? markdown, string text) =>
        MarkdownPreview.PlainText(markdown).Should().Be(text);

    [Theory]
    [InlineData("**Holiday\nDecorations**", "Holiday")]
    [InlineData("# **Holiday\nDecorations**", "Holiday")]
    [InlineData("Lights\n\n**Holiday Decorations**", "Lights")]
    [InlineData("**(Holiday\nDecorations)**", "(Holiday")]
    public void A_bin_lists_the_first_line_of_its_description(string description, string preview)
    {
        var bin = new StorageBinDto { Description = description };

        MarkdownPreview.PlainText(bin.DescriptionPreview).Should().Be(preview);
    }

    [Theory]
    [InlineData(240, "*")]
    [InlineData(150, "[")]
    [InlineData(25_000, "*a")]
    public void Deep_nesting_still_gives_a_preview(int count, string repeated)
    {
        // Older descriptions have no length limit, and Markdig throws past its nesting limit.
        var markdown = string.Concat(Enumerable.Repeat(repeated, count)) + "a" + new string('*', count);

        var preview = MarkdownPreview.PlainText(markdown);

        preview.Should().NotBeEmpty();
        preview.Length.Should().BeLessThanOrEqualTo(500);
    }

    [Fact]
    public void Markdown_too_deep_to_read_is_shown_as_written()
    {
        var markdown = new string('[', 150) + " Lights";

        MarkdownPreview.PlainText(markdown).Should().Be(markdown);
    }

    [Fact]
    public void A_long_first_line_is_cut_short()
    {
        var markdown = "Lights " + new string('x', 5_000);

        MarkdownPreview.PlainText(markdown).Should().StartWith("Lights x").And.HaveLength(500);
    }

    [Fact]
    public void Html_is_shown_as_written_not_run() =>
        MarkdownPreview.PlainText("<b>Tools</b>").Should().Be("<b>Tools</b>");
}
