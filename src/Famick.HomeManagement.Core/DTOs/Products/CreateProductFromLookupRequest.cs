namespace Famick.HomeManagement.Core.DTOs.Products;

public class CreateProductFromLookupRequest
{
    public string Name { get; set; } = string.Empty;
    public string? Brand { get; set; }
    public string? Description { get; set; }
    [System.Obsolete("Use Barcodes instead")]
    public string? Barcode => Barcodes.FirstOrDefault()?.Data;
    public List<Barcode> Barcodes { get; set; } = [];
    public string? OriginalSearchBarcode { get; set; }
    public string? Category { get; set; }
    public string? ImageUrl { get; set; }
    public string? ThumbnailUrl { get; set; }
    public string? ExternalId { get; set; }
    public string? SourceType { get; set; }
    public string? PluginId { get; set; }
    public Guid? ShoppingLocationId { get; set; }
    public string? Aisle { get; set; }
    public string? Shelf { get; set; }
    public string? Department { get; set; }
    public decimal? Price { get; set; }

    /// <summary>Where the product is kept. Null for the household's default location.</summary>
    public Guid? LocationId { get; set; }

    /// <summary>The unit it is bought in. Null for the stock unit, or the household's default unit.</summary>
    public Guid? QuantityUnitIdPurchase { get; set; }

    /// <summary>The unit it is stocked in. Null for the purchase unit, or the household's default unit.</summary>
    public Guid? QuantityUnitIdStock { get; set; }
}
