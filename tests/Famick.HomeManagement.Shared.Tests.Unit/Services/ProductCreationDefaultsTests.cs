using Famick.HomeManagement.Core.DTOs.Products;
using Famick.HomeManagement.Core.Exceptions;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Infrastructure.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Famick.HomeManagement.Shared.Tests.Unit.Services;

/// <summary>
/// The location and units a product created from a lookup, from free text or from the master catalog
/// gets (#141): the caller's when it names them, otherwise the same household defaults every time.
/// </summary>
public class ProductCreationDefaultsTests : IDisposable
{
    private readonly HomeManagementDbContext _context;
    private readonly ProductsService _products;
    private readonly Guid _tenantId = Guid.NewGuid();

    // Added out of order, so a query without an ordering would not find the defaults first.
    private readonly Guid _garage = Guid.NewGuid();
    private readonly Guid _pantry = Guid.NewGuid();
    private readonly Guid _attic = Guid.NewGuid();
    private readonly Guid _pack = Guid.NewGuid();
    private readonly Guid _box = Guid.NewGuid();
    private readonly Guid _can = Guid.NewGuid();

    public ProductCreationDefaultsTests()
    {
        _context = new HomeManagementDbContext(new DbContextOptionsBuilder<HomeManagementDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);
        _products = new ProductsService(_context, Mock.Of<IFileStorageService>(), Mock.Of<IFileUrlService>(),
            Mock.Of<IOutboundHttpFetcher>(), Mock.Of<IMasterProductImageResolver>(), Mock.Of<IProductSearchService>(),
            Mock.Of<ICatalogChildProductService>(), Mock.Of<ITenantProvider>(t => t.TenantId == _tenantId),
            NullLogger<ProductsService>.Instance);

        _context.Locations.AddRange(
            new Location { Id = _garage, TenantId = _tenantId, Name = "Garage", SortOrder = 2 },
            new Location { Id = _pantry, TenantId = _tenantId, Name = "Pantry", SortOrder = 1 },
            new Location { Id = _attic, TenantId = _tenantId, Name = "Attic", SortOrder = 0, IsActive = false });
        _context.QuantityUnits.AddRange(
            new QuantityUnit { Id = _pack, TenantId = _tenantId, Name = "Pack", NamePlural = "Packs" },
            new QuantityUnit { Id = _box, TenantId = _tenantId, Name = "Box", NamePlural = "Boxes", IsActive = false },
            new QuantityUnit { Id = _can, TenantId = _tenantId, Name = "Can", NamePlural = "Cans" });
        _context.SaveChanges();
    }

    public void Dispose()
    {
        _context.Database.EnsureDeleted();
        _context.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task A_lookup_product_takes_the_location_and_units_the_caller_names()
    {
        var created = await _products.CreateFromLookupAsync(new CreateProductFromLookupRequest
        {
            Name = "Motor oil",
            LocationId = _garage,
            QuantityUnitIdPurchase = _pack,
            QuantityUnitIdStock = _can
        });

        created.LocationId.Should().Be(_garage);
        created.QuantityUnitIdPurchase.Should().Be(_pack);
        created.QuantityUnitIdStock.Should().Be(_can);
    }

    [Fact]
    public async Task A_single_unit_named_by_the_caller_is_used_for_purchase_and_stock()
    {
        var created = await _products.CreateFromLookupAsync(new CreateProductFromLookupRequest
        {
            Name = "Soup",
            QuantityUnitIdStock = _can
        });

        created.QuantityUnitIdPurchase.Should().Be(_can);
        created.QuantityUnitIdStock.Should().Be(_can);
        created.LocationId.Should().Be(_pantry);
    }

    [Fact]
    public async Task Without_them_a_lookup_product_goes_to_the_first_active_location_and_unit()
    {
        var created = await _products.CreateFromLookupAsync(new CreateProductFromLookupRequest { Name = "Crackers" });

        created.LocationId.Should().Be(_pantry);
        created.QuantityUnitIdPurchase.Should().Be(_can);
        created.QuantityUnitIdStock.Should().Be(_can);
    }

    [Fact]
    public async Task A_free_text_product_goes_to_the_first_active_location_and_unit()
    {
        var created = await _products.CreateFromFreeTextAsync("Batteries");

        created.LocationId.Should().Be(_pantry);
        created.QuantityUnitIdPurchase.Should().Be(_can);
        created.QuantityUnitIdStock.Should().Be(_can);
    }

    [Fact]
    public async Task A_household_with_a_piece_unit_counts_new_products_in_pieces()
    {
        var piece = Guid.NewGuid();
        _context.QuantityUnits.Add(new QuantityUnit { Id = piece, TenantId = _tenantId, Name = "Piece", NamePlural = "Pieces" });
        await _context.SaveChangesAsync();

        var fromLookup = await _products.CreateFromLookupAsync(new CreateProductFromLookupRequest { Name = "Crackers" });
        var fromText = await _products.CreateFromFreeTextAsync("Batteries");

        fromLookup.QuantityUnitIdStock.Should().Be(piece);
        fromText.QuantityUnitIdStock.Should().Be(piece);
    }

    [Fact]
    public async Task A_location_or_unit_the_household_does_not_have_is_rejected()
    {
        var unknownLocation = () => _products.CreateFromLookupAsync(new CreateProductFromLookupRequest
        {
            Name = "Crackers",
            LocationId = Guid.NewGuid()
        });
        var unknownUnit = () => _products.CreateFromLookupAsync(new CreateProductFromLookupRequest
        {
            Name = "Crackers",
            QuantityUnitIdPurchase = Guid.NewGuid()
        });

        await unknownLocation.Should().ThrowAsync<EntityNotFoundException>();
        await unknownUnit.Should().ThrowAsync<EntityNotFoundException>();
        (await _context.Products.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task An_unknown_location_is_reported_even_when_the_household_has_no_unit_to_default_to()
    {
        foreach (var unit in _context.QuantityUnits)
            unit.IsActive = false;
        await _context.SaveChangesAsync();

        var create = () => _products.CreateFromLookupAsync(new CreateProductFromLookupRequest
        {
            Name = "Crackers",
            LocationId = Guid.NewGuid()
        });

        await create.Should().ThrowAsync<EntityNotFoundException>();
    }

    [Fact]
    public async Task A_rejected_request_does_not_leave_its_new_category_behind()
    {
        var create = () => _products.CreateFromLookupAsync(new CreateProductFromLookupRequest
        {
            Name = "Crackers",
            Category = "Snacks",
            LocationId = Guid.NewGuid()
        });

        await create.Should().ThrowAsync<EntityNotFoundException>();
        (await _context.ProductGroups.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_master_unit_hint_the_household_has_no_unit_for_falls_back_to_pieces()
    {
        var piece = Guid.NewGuid();
        _context.QuantityUnits.Add(new QuantityUnit { Id = piece, TenantId = _tenantId, Name = "Piece", NamePlural = "Pieces" });
        await _context.SaveChangesAsync();
        var master = AddMaster("Paper towels", locationHint: "Pantry", unitHint: "Roll");

        var created = await _products.EnsureProductFromMasterAsync(master.Id);

        created.QuantityUnitIdStock.Should().Be(piece);
    }

    [Fact]
    public async Task A_master_product_takes_its_hinted_location_and_unit_else_the_same_defaults()
    {
        var hinted = AddMaster("Motor oil", locationHint: "Garage", unitHint: "Pack");
        var unhinted = AddMaster("Paper towels", locationHint: "Linen closet", unitHint: "Roll");

        var fromHinted = await _products.EnsureProductFromMasterAsync(hinted.Id);
        var fromUnhinted = await _products.EnsureProductFromMasterAsync(unhinted.Id);

        fromHinted.LocationId.Should().Be(_garage);
        fromHinted.QuantityUnitIdStock.Should().Be(_pack);
        fromUnhinted.LocationId.Should().Be(_pantry);
        fromUnhinted.QuantityUnitIdStock.Should().Be(_can);
    }

    [Fact]
    public async Task A_household_with_no_active_location_gets_a_clear_error()
    {
        foreach (var location in _context.Locations)
            location.IsActive = false;
        await _context.SaveChangesAsync();

        var create = () => _products.CreateFromFreeTextAsync("Batteries");

        await create.Should().ThrowAsync<DomainException>().WithMessage("No locations configured*");
    }

    private MasterProduct AddMaster(string name, string locationHint, string unitHint)
    {
        var master = new MasterProduct
        {
            Id = Guid.NewGuid(),
            Name = name,
            DefaultLocationHint = locationHint,
            DefaultQuantityUnitHint = unitHint
        };
        _context.MasterProducts.Add(master);
        _context.SaveChanges();
        return master;
    }
}
