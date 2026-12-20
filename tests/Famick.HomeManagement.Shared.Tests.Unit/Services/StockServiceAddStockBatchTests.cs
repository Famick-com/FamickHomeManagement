using System.ComponentModel.DataAnnotations;
using Famick.HomeManagement.Core.Configuration;
using Famick.HomeManagement.Core.DTOs.Stock;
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
/// Adding stock in a batch: each individual item is an entry of its own amount, 1 when the item
/// doesn't give one.
/// </summary>
public class StockServiceAddStockBatchTests : IDisposable
{
    private readonly HomeManagementDbContext _context;
    private readonly StockService _service;

    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _userId = Guid.NewGuid();
    private readonly Guid _pantryId = Guid.NewGuid();
    private readonly Guid _productId = Guid.NewGuid();

    public StockServiceAddStockBatchTests()
    {
        var options = new DbContextOptionsBuilder<HomeManagementDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;

        _context = new HomeManagementDbContext(options);

        var tenantProvider = new Mock<ITenantProvider>();
        tenantProvider.Setup(t => t.TenantId).Returns(_tenantId);
        tenantProvider.Setup(t => t.UserId).Returns(_userId);

        _service = new StockService(_context, tenantProvider.Object, new Mock<IFileUrlService>().Object,
            Options.Create(new NotificationSettings()));

        _context.Locations.Add(new Location { Id = _pantryId, Name = "Pantry", TenantId = _tenantId });
        var unit = new QuantityUnit { Id = Guid.NewGuid(), Name = "Kilogram", TenantId = _tenantId };
        _context.QuantityUnits.Add(unit);
        _context.Products.Add(new Product
        {
            Id = _productId,
            Name = "Flour",
            LocationId = _pantryId,
            QuantityUnitIdPurchase = unit.Id,
            QuantityUnitIdStock = unit.Id,
            TenantId = _tenantId
        });
        _context.SaveChanges();
    }

    public void Dispose() => _context.Dispose();

    private Task<List<StockEntryDto>> AddAsync(params IndividualStockItem[] items) =>
        _service.AddStockBatchAsync(new AddStockBatchRequest
        {
            ProductId = _productId,
            LocationId = _pantryId,
            IndividualItems = items.ToList()
        });

    [Fact]
    public async Task AnItemWithoutAnAmountAddsOne()
    {
        await AddAsync(new IndividualStockItem(), new IndividualStockItem());

        _context.Stock.Select(s => s.Amount).Should().Equal(1m, 1m);
        _context.StockLog.Select(l => l.Amount).Should().Equal(1m, 1m);
    }

    [Fact]
    public async Task AnItemAddsItsOwnAmount()
    {
        var bestBefore = new DateTime(2027, 3, 1, 0, 0, 0, DateTimeKind.Utc);

        await AddAsync(new IndividualStockItem { Amount = 1.5m, BestBeforeDate = bestBefore });

        var entry = _context.Stock.Single();
        entry.Amount.Should().Be(1.5m);
        entry.BestBeforeDate.Should().Be(bestBefore);
        _context.StockLog.Single().Amount.Should().Be(1.5m, "the purchase log records what was added");
    }

    [Fact]
    public async Task ItemsWithAndWithoutAnAmountMix()
    {
        await AddAsync(
            new IndividualStockItem(),
            new IndividualStockItem { Amount = 0.25m },
            new IndividualStockItem { Amount = 3m });

        _context.Stock.Sum(s => s.Amount).Should().Be(4.25m);
        _context.Stock.Should().HaveCount(3);
    }

    [Fact]
    public async Task APhonesLocalDatesAreStoredAsUtcOnTheSameDay()
    {
        // The app sends DateTime.Today, which arrives as Kind=Local; PostgreSQL takes only UTC.
        var bestBefore = new DateTime(2027, 3, 1, 0, 0, 0, DateTimeKind.Local);
        var purchased = new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Local);

        await _service.AddStockBatchAsync(new AddStockBatchRequest
        {
            ProductId = _productId,
            LocationId = _pantryId,
            PurchasedDate = purchased,
            IndividualItems = [new IndividualStockItem { BestBeforeDate = bestBefore }]
        });

        var entry = _context.Stock.Single();
        entry.BestBeforeDate.Should().Be(new DateTime(2027, 3, 1, 0, 0, 0, DateTimeKind.Utc));
        entry.BestBeforeDate!.Value.Kind.Should().Be(DateTimeKind.Utc);
        entry.PurchasedDate.Should().Be(new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc));
        entry.PurchasedDate.Kind.Should().Be(DateTimeKind.Utc);
    }

    [Fact]
    public async Task AUtcPurchaseTimeIsKept()
    {
        // The web app's Add Stock dialog sends DateTime.UtcNow; entries are used up in that order.
        var purchased = new DateTime(2026, 12, 20, 15, 42, 7, DateTimeKind.Utc);

        await _service.AddStockBatchAsync(new AddStockBatchRequest
        {
            ProductId = _productId,
            LocationId = _pantryId,
            PurchasedDate = purchased,
            IndividualItems = [new IndividualStockItem()]
        });

        _context.Stock.Single().PurchasedDate.Should().Be(purchased);
    }

    [Fact]
    public void ABatchIsAtMost500Items()
    {
        var request = new AddStockBatchRequest
        {
            ProductId = _productId,
            IndividualItems = Enumerable.Range(0, 501).Select(_ => new IndividualStockItem()).ToList()
        };

        Validator.TryValidateObject(request, new ValidationContext(request), null, validateAllProperties: true)
            .Should().BeFalse();

        request.IndividualItems.RemoveAt(0);
        Validator.TryValidateObject(request, new ValidationContext(request), null, validateAllProperties: true)
            .Should().BeTrue();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void AnAmountMustBeAboveZero(int amount)
    {
        var item = new IndividualStockItem { Amount = amount };

        Validator.TryValidateObject(item, new ValidationContext(item), null, validateAllProperties: true)
            .Should().BeFalse();
    }

    [Fact]
    public void NoAmountIsValid()
    {
        var item = new IndividualStockItem();

        Validator.TryValidateObject(item, new ValidationContext(item), null, validateAllProperties: true)
            .Should().BeTrue();
    }
}
