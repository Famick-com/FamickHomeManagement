using System.ComponentModel.DataAnnotations;

namespace Famick.HomeManagement.Core.DTOs.Stock;

/// <summary>
/// Request to add a new stock entry.
/// </summary>
public class AddStockRequest
{
    [Required]
    public Guid ProductId { get; set; }

    [Required]
    [StockAmountRange]
    public decimal Amount { get; set; }

    public DateTime? BestBeforeDate { get; set; }

    public DateTime? PurchasedDate { get; set; }

    [StockAmountRange(allowZero: true)]
    public decimal? Price { get; set; }

    public Guid? LocationId { get; set; }

    public Guid? ShoppingLocationId { get; set; }

    public string? Note { get; set; }
}
