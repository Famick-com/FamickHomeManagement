namespace Famick.HomeManagement.Core.Helpers;

/// <summary>
/// A household's name as it reads inside a sentence ("shared by …"). Households name themselves
/// "The Bennett Household", "The Bennetts", "Smith Household" or just "Smith", so the "the" and
/// "household" a sentence adds go only where the name doesn't already say them.
/// </summary>
public static class HouseholdNames
{
    /// <summary>
    /// "The Bennett Household" and "The Bennetts" as written, "the Smith Household" for a name ending
    /// in "household", "the Smith household" otherwise; an unnamed household is "another household".
    /// </summary>
    public static string TheHousehold(string? name)
    {
        var household = name?.Trim();
        if (string.IsNullOrEmpty(household) || household.Equals("the", StringComparison.OrdinalIgnoreCase))
            return "another household";
        if (household.StartsWith("the ", StringComparison.OrdinalIgnoreCase))
            return household;

        return household.EndsWith("household", StringComparison.OrdinalIgnoreCase)
            ? $"the {household}"
            : $"the {household} household";
    }
}
