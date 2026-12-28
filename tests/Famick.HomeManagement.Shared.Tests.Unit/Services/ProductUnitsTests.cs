using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Infrastructure.Services;
using FluentAssertions;

namespace Famick.HomeManagement.Shared.Tests.Unit.Services;

public class ProductUnitsTests
{
    private static readonly Guid Stock = Guid.NewGuid();
    private static readonly Guid Package = Guid.NewGuid();

    private static Product Bought(decimal factor) => new()
    {
        Name = "Rice", QuantityUnitIdStock = Stock, QuantityUnitIdPurchase = Package, QuantityUnitFactorPurchaseToStock = factor
    };

    [Theory]
    [InlineData(1001, 1000, 2)]      // one stock unit over a package is another, whatever the factor
    [InlineData(24.0004, 12, 2)]     // a hair over, left by converting units, isn't
    [InlineData(1.2, 0.5, 3)]        // a package smaller than a stock unit
    [InlineData(0.001, 1000, 1)]     // anything to buy is at least one
    public void ToPurchaseToBuy_RoundsUpToWholePackages(decimal stockAmount, decimal factor, decimal expected) =>
        ProductUnits.ToPurchaseToBuy(Bought(factor), stockAmount).Should().Be(expected);

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    public void ToPurchaseToBuy_NothingToBuyIsNothing(decimal stockAmount) =>
        ProductUnits.ToPurchaseToBuy(Bought(12), stockAmount).Should().Be(0);

    [Fact]
    public void ToPurchaseToBuy_WithNoFactor_IsTheStockAmount() =>
        ProductUnits.ToPurchaseToBuy(Bought(0), 2.5m).Should().Be(2.5m);

    [Fact]
    public void ToPurchaseToBuy_BoughtInTheStockUnit_IsTheStockAmount()
    {
        var product = new Product { Name = "Rice", QuantityUnitIdStock = Stock, QuantityUnitIdPurchase = Stock, QuantityUnitFactorPurchaseToStock = 1 };

        ProductUnits.ToPurchaseToBuy(product, 0.0005m).Should().Be(0.0005m);
    }
}
