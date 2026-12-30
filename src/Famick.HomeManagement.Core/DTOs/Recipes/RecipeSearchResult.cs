namespace Famick.HomeManagement.Core.DTOs.Recipes;

/// <summary>The first recipes a search found, and how many there were in all.</summary>
public class RecipeSearchResult
{
    public List<RecipeSearchMatch> Recipes { get; set; } = new();
    public int Total { get; set; }
}

public class RecipeSearchMatch
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public int Servings { get; set; }

    /// <summary>The household average in stars, to one decimal place, or null when nobody has rated.</summary>
    public decimal? AverageRating { get; set; }

    /// <summary>The caller's own rating in stars, or null when they haven't rated.</summary>
    public decimal? MyRating { get; set; }
}
