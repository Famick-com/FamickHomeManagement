using System.Text.Json;
using System.Text.RegularExpressions;
using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.UI.Services;
using FluentAssertions;

namespace Famick.HomeManagement.Tests.Unit.Services;

/// <summary>Add Contact asks where the person goes, and the new-contact page is told (#355).</summary>
public class NewContactPlacementTests
{
    [Fact]
    public void A_household_or_business_the_household_has_is_passed_by_id()
    {
        var id = Guid.NewGuid();

        NewContactPlacement.In(id).Route.Should().Be($"/contacts/new?groupId={id}");
    }

    [Fact]
    public void A_new_one_is_passed_by_name_and_type()
    {
        NewContactPlacement.InNew(ContactType.Business, "Hartley Heating & Plumbing").Route
            .Should().Be("/contacts/new?newGroup=Hartley%20Heating%20%26%20Plumbing&groupType=Business");
    }

    [Theory]
    [InlineData("The Nguyen Family", "Household", ContactType.Household)]
    [InlineData(" Hartley ", "Business", ContactType.Business)]
    [InlineData("Smith", null, ContactType.Household)]
    public void A_link_names_a_household_or_a_business(string name, string? type, ContactType expected)
    {
        NewContactPlacement.NewGroupFrom(name, type).Should().Be((expected, name.Trim()));
    }

    [Theory]
    [InlineData("Smith", "1")]
    [InlineData("Smith", "Household,Business")]
    [InlineData("Smith", "Person")]
    [InlineData("  ", "Household")]
    [InlineData(null, "Household")]
    public void Anything_else_names_nothing(string? name, string? type)
    {
        NewContactPlacement.NewGroupFrom(name, type).Should().BeNull();
        NewContactPlacement.NewGroupFrom(new string('x', NewContactPlacement.MaxNameLength + 1), "Household").Should().BeNull();
    }

    [Fact]
    public void Every_message_the_dialog_shows_exists()
    {
        var root = FindRepoRoot();
        var dialog = File.ReadAllText(Path.Combine(root, "src", "Famick.HomeManagement.UI", "Components", "Contacts", "NewContactPlacementDialog.razor"));
        var keys = Regex.Matches(dialog, @"L\[""(?<key>[^""]+)""").Select(m => m.Groups["key"].Value).Distinct().ToList();
        var locale = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(root, "src", "Famick.HomeManagement.UI", "wwwroot", "locales", "en.json"))).RootElement;

        keys.Should().NotBeEmpty();
        keys.Where(key => !IsString(locale, key)).Should().BeEmpty("a missing key renders as its own name");
    }

    private static bool IsString(JsonElement current, string key)
    {
        foreach (var segment in key.Split('.'))
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(segment, out current))
                return false;
        }
        return current.ValueKind == JsonValueKind.String;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Famick.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Famick.sln not found above the test output.");
    }
}
