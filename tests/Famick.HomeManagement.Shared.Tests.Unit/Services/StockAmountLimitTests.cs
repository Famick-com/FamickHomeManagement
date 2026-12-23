using System.ComponentModel.DataAnnotations;
using Famick.HomeManagement.Core.Configuration;
using Famick.HomeManagement.Core.DTOs.ShoppingLists;
using Famick.HomeManagement.Core.DTOs.Stock;
using Famick.HomeManagement.Core.Exceptions;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Infrastructure.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Moq;

namespace Famick.HomeManagement.Shared.Tests.Unit.Services;

/// <summary>
/// Stock amounts and prices are stored as numeric(18,4). One above the largest failed when it was
/// saved, as a 500; it is refused as a bad request instead.
/// </summary>
public class StockAmountLimitTests : IDisposable
{
    private const decimal Max = StockAmounts.MaxValue;
    private const decimal TooMuch = StockAmounts.MaxValue + 1;

    private readonly HomeManagementDbContext _context;
    private readonly StockService _service;
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _productId = Guid.NewGuid();

    public StockAmountLimitTests()
    {
        var options = new DbContextOptionsBuilder<HomeManagementDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;
        _context = new HomeManagementDbContext(options);

        var tenantProvider = new Mock<ITenantProvider>();
        tenantProvider.Setup(t => t.TenantId).Returns(_tenantId);
        tenantProvider.Setup(t => t.UserId).Returns(Guid.NewGuid());

        _service = new StockService(_context, tenantProvider.Object, new Mock<IFileUrlService>().Object,
            Options.Create(new NotificationSettings()));

        var unit = new QuantityUnit { Id = Guid.NewGuid(), Name = "Piece", TenantId = _tenantId };
        _context.QuantityUnits.Add(unit);
        _context.Products.Add(new Product
        {
            Id = _productId,
            Name = "Rice",
            QuantityUnitIdPurchase = unit.Id,
            QuantityUnitIdStock = unit.Id,
            TenantId = _tenantId
        });
        _context.SaveChanges();
    }

    public void Dispose() => _context.Dispose();

    [Fact]
    public void The_message_names_the_limit()
        => StockAmounts.TooLargeMessage.Should().Contain(
            StockAmounts.MaxValue.ToString("N0", System.Globalization.CultureInfo.InvariantCulture));

    public static TheoryData<string, Func<decimal, object>> Requests => new()
    {
        { "add amount", v => new AddStockRequest { ProductId = Guid.NewGuid(), Amount = v } },
        { "add price", v => new AddStockRequest { ProductId = Guid.NewGuid(), Amount = 1, Price = v } },
        { "batch bulk amount", v => new AddStockBatchRequest { ProductId = Guid.NewGuid(), BulkAmount = v } },
        { "batch price", v => new AddStockBatchRequest { ProductId = Guid.NewGuid(), BulkAmount = 1, Price = v } },
        { "batch item amount", v => new IndividualStockItem { Amount = v } },
        { "adjust amount", v => new AdjustStockRequest { Amount = v } },
        { "consume amount", v => new ConsumeStockRequest { Amount = v } },
        { "open remaining amount", v => new OpenProductRequest { RemainingAmount = v } },
        { "move to inventory amount", v => new MoveToInventoryItem { Amount = v } },
        { "move to inventory price", v => new MoveToInventoryItem { Amount = 1, Price = v } },
    };

    [Theory]
    [MemberData(nameof(Requests))]
    public void The_largest_amount_is_accepted(string _, Func<decimal, object> request)
        => IsValid(request(Max)).Should().BeTrue();

    [Theory]
    [MemberData(nameof(Requests))]
    public void A_larger_amount_is_refused(string _, Func<decimal, object> request)
        => IsValid(request(TooMuch)).Should().BeFalse();

    [Theory]
    [MemberData(nameof(Requests))]
    public void A_fraction_over_the_limit_is_refused(string _, Func<decimal, object> request)
        => IsValid(request(Max + 0.0001m)).Should().BeFalse(); // a double would round it down to the limit

    [Fact]
    public async Task A_derived_amount_above_the_largest_is_refused_before_anything_is_saved()
    {
        // Moving a shopping purchase to stock multiplies its amount by the product's unit factor.
        var request = new AddStockRequest { ProductId = _productId, Amount = TooMuch };

        var add = () => _service.AddStockAsync(request);

        await add.Should().ThrowAsync<BusinessRuleViolationException>();
        _context.ChangeTracker.Entries<StockEntry>().Should().BeEmpty();
        _context.ChangeTracker.Entries<StockLog>().Should().BeEmpty();
    }

    [Fact]
    public async Task A_derived_price_above_the_largest_is_refused()
    {
        // ...and divides its price by the factor, which a factor below 1 makes larger.
        var request = new AddStockRequest { ProductId = _productId, Amount = 1, Price = TooMuch };

        var add = () => _service.AddStockAsync(request);

        await add.Should().ThrowAsync<BusinessRuleViolationException>();
    }

    [Fact]
    public async Task The_largest_amount_is_stored()
    {
        var entry = await _service.AddStockAsync(new AddStockRequest { ProductId = _productId, Amount = Max, Price = Max });

        entry.Amount.Should().Be(Max);
    }

    private static bool IsValid(object request) =>
        Validator.TryValidateObject(request, new ValidationContext(request), null, validateAllProperties: true);
}
