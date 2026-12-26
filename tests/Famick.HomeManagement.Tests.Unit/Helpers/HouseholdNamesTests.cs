using Famick.HomeManagement.Core.Helpers;
using FluentAssertions;

namespace Famick.HomeManagement.Tests.Unit.Helpers;

public class HouseholdNamesTests
{
    [Theory]
    [InlineData("The Bennett Household", "The Bennett Household")]
    [InlineData("The Bennetts", "The Bennetts")]
    [InlineData("the bennetts", "the bennetts")]
    [InlineData("Smith Household", "the Smith Household")]
    [InlineData("Smith household", "the Smith household")]
    [InlineData("Smith", "the Smith household")]
    [InlineData("  Smith  ", "the Smith household")]
    [InlineData("Theodore", "the Theodore household")]
    [InlineData("Thea", "the Thea household")]
    public void TheHousehold_SaysTheAndHouseholdOnlyWhereTheNameDoesnt(string name, string expected)
    {
        HouseholdNames.TheHousehold(name).Should().Be(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("The")]
    public void TheHousehold_UnnamedIsAnotherHousehold(string? name)
    {
        HouseholdNames.TheHousehold(name).Should().Be("another household");
    }
}
