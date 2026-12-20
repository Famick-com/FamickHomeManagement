using Famick.HomeManagement.Core.DTOs.Products;
using Famick.HomeManagement.Core.Exceptions;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Core.Interfaces.Plugins;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Infrastructure.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace Famick.HomeManagement.Shared.Tests.Unit.Services;

/// <summary>
/// A product made from lookup data (#320): a product the household already has is found as a scan of
/// the barcode finds it, and the barcodes and category a new one gets are ones the rest of the app can use.
/// </summary>
public class ProductFromLookupTests : IDisposable
{
    // Cheerios: the UPC-A, and the same code as an EAN-13.
    private const string CheeriosUpc = "016000275645";
    private const string CheeriosEan = "0016000275645";
    private const string ColaCansUpc = "049000028904";

    private readonly HomeManagementDbContext _context;
    private readonly ProductsService _products;
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _pantry = Guid.NewGuid();
    private readonly Guid _piece = Guid.NewGuid();

    public ProductFromLookupTests()
    {
        _context = new HomeManagementDbContext(new DbContextOptionsBuilder<HomeManagementDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

        // The search and catalog services a scan goes through, not stand-ins for them.
        var tenant = Mock.Of<ITenantProvider>(t => t.TenantId == _tenantId);
        var factory = new Mock<IDbContextFactory<HomeManagementDbContext>>();
        factory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(_context);
        var search = new ProductSearchService(_context, factory.Object, Mock.Of<IFileUrlService>(),
            Mock.Of<IMasterProductImageResolver>(), new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())),
            tenant, NullLogger<ProductSearchService>.Instance);
        var catalog = new CatalogChildProductService(_context, Mock.Of<IProductLookupService>(), search,
            Mock.Of<ICatalogChildEnrichmentRunner>(), tenant, NullLogger<CatalogChildProductService>.Instance);
        _products = new ProductsService(_context, Mock.Of<IFileStorageService>(), Mock.Of<IFileUrlService>(),
            Mock.Of<IOutboundHttpFetcher>(), Mock.Of<IMasterProductImageResolver>(), search, catalog, tenant,
            NullLogger<ProductsService>.Instance);

        _context.Locations.Add(new Location { Id = _pantry, TenantId = _tenantId, Name = "Pantry" });
        _context.QuantityUnits.Add(new QuantityUnit { Id = _piece, TenantId = _tenantId, Name = "Piece", NamePlural = "Pieces" });
        _context.SaveChanges();
    }

    public void Dispose()
    {
        _context.Database.EnsureDeleted();
        _context.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task A_barcode_the_household_holds_in_another_form_returns_that_product()
    {
        var cheerios = AddProduct("Cheerios", CheeriosUpc);

        var result = await _products.CreateFromLookupAsync(new CreateProductFromLookupRequest
        {
            Name = "Cheerios Original",
            OriginalSearchBarcode = $" {CheeriosEan} ",
        });

        result.Id.Should().Be(cheerios.Id);
        result.Name.Should().Be("Cheerios");
        _context.Products.Should().ContainSingle();
    }

    [Fact]
    public async Task A_barcode_typed_in_by_hand_with_a_space_still_finds_its_product()
    {
        var oats = AddProduct("Oats", "QR OATS");

        var result = await _products.CreateFromLookupAsync(new CreateProductFromLookupRequest
        {
            Name = "Rolled oats",
            OriginalSearchBarcode = "QR OATS",
        });

        result.Id.Should().Be(oats.Id);
        _context.Products.Should().ContainSingle();
    }

    [Fact]
    public async Task A_product_already_held_comes_back_whatever_location_the_request_names()
    {
        var cheerios = AddProduct("Cheerios", CheeriosUpc);

        var result = await _products.CreateFromLookupAsync(new CreateProductFromLookupRequest
        {
            Name = "Cheerios",
            OriginalSearchBarcode = CheeriosUpc,
            LocationId = Guid.NewGuid(),
        });

        result.Id.Should().Be(cheerios.Id);
    }

    [Fact]
    public async Task The_barcode_searched_for_is_matched_before_the_lookups_own()
    {
        // The lookup also lists a catalog child barcode; the household's own product for the barcode
        // it searched wins, and nothing is created for the other.
        var cheerios = AddProduct("Cheerios", CheeriosUpc);
        AddCatalogChild(ColaCansUpc);

        var result = await _products.CreateFromLookupAsync(new CreateProductFromLookupRequest
        {
            Name = "Cheerios",
            Barcodes = [new Barcode { Data = ColaCansUpc, Type = BarcodeType.UpcA }],
            OriginalSearchBarcode = CheeriosUpc,
        });

        result.Id.Should().Be(cheerios.Id);
        _context.Products.Should().ContainSingle();
    }

    [Fact]
    public async Task A_catalog_child_barcode_becomes_its_specific_product_as_a_scan_would()
    {
        AddCatalogChild(ColaCansUpc, "Cola, 12 cans");

        var result = await _products.CreateFromLookupAsync(new CreateProductFromLookupRequest
        {
            Name = "Coca-Cola 12pk",
            OriginalSearchBarcode = ColaCansUpc,
        });

        result.Name.Should().Be("Cola, 12 cans");
        var child = await _context.Products.SingleAsync(p => p.Id == result.Id);
        child.ParentProductId.Should().NotBeNull("it is created under the household's copy of the generic product");
        _context.Products.Should().NotContain(p => p.Name == "Coca-Cola 12pk");
    }

    [Fact]
    public async Task Only_a_barcode_a_product_could_keep_creates_a_catalog_child()
    {
        // A zero-width space inside the catalog child's UPC: the digits match, the text isn't one to keep.
        AddCatalogChild(ColaCansUpc, "Cola, 12 cans");

        var result = await _products.CreateFromLookupAsync(new CreateProductFromLookupRequest
        {
            Name = "Cola",
            OriginalSearchBarcode = "0490\u200B00028904",
        });

        result.Name.Should().Be("Cola");
        _context.Products.Should().NotContain(p => p.Name == "Cola, 12 cans");
        _context.ProductBarcodes.AsEnumerable().Should().OnlyContain(b => b.Barcode.All(c => c > ' ' && c <= '~'));
    }

    [Fact]
    public async Task Barcodes_the_app_could_not_find_again_are_left_off()
    {
        var created = await _products.CreateFromLookupAsync(new CreateProductFromLookupRequest
        {
            Name = "Oats",
            Barcodes =
            [
                new Barcode { Data = CheeriosUpc, Type = BarcodeType.UpcA },
                new Barcode { Data = "0016 0002", Type = BarcodeType.UpcA },
                new Barcode { Data = "line\nbreak", Type = BarcodeType.QrCode },
                new Barcode { Data = "0016\u200B000275645", Type = BarcodeType.Ean13 },
                new Barcode { Data = "\u0660\u0661\u0666\u0660\u0660\u0660\u0662\u0667\u0665\u0666\u0664\u0665", Type = BarcodeType.UpcA },
                new Barcode { Data = new string('9', 201), Type = BarcodeType.QrCode },
                new Barcode { Data = new string('8', 200), Type = BarcodeType.QrCode },
                new Barcode { Data = "   ", Type = BarcodeType.UpcA },
            ],
            OriginalSearchBarcode = CheeriosUpc,
        });

        _context.ProductBarcodes.Where(b => b.ProductId == created.Id).Select(b => b.Barcode)
            .Should().BeEquivalentTo(CheeriosUpc, new string('8', 200));
    }

    [Fact]
    public async Task At_most_ten_barcodes_are_taken_from_one_lookup()
    {
        var created = await _products.CreateFromLookupAsync(new CreateProductFromLookupRequest
        {
            Name = "Oats",
            Barcodes = Enumerable.Range(0, 25)
                .Select(i => new Barcode { Data = $"QR-OATS-{i:00}", Type = BarcodeType.QrCode })
                .ToList(),
        });

        _context.ProductBarcodes.Count(b => b.ProductId == created.Id).Should().Be(10);
    }

    [Theory]
    [InlineData("  Breakfast \n cereals\t", "Breakfast cereals")]
    [InlineData("Snacks\u0000\u0007", "Snacks")]
    [InlineData("Snac\u200Bks\u202E", "Snacks")]
    [InlineData("Snacks\U000E0001", "Snacks")]
    [InlineData("\U0001F34E Fruit", "\U0001F34E Fruit")]
    public async Task A_category_becomes_a_tidy_group_name(string category, string groupName)
    {
        var created = await _products.CreateFromLookupAsync(new CreateProductFromLookupRequest
        {
            Name = "Granola",
            Category = category,
        });

        _context.ProductGroups.Single(g => g.Id == created.ProductGroupId).Name.Should().Be(groupName);
    }

    [Fact]
    public async Task A_category_matching_a_group_in_another_case_uses_that_group()
    {
        var cereals = new ProductGroup { Id = Guid.NewGuid(), TenantId = _tenantId, Name = "Breakfast Cereals" };
        _context.ProductGroups.Add(cereals);
        await _context.SaveChangesAsync();

        var created = await _products.CreateFromLookupAsync(new CreateProductFromLookupRequest
        {
            Name = "Granola",
            Category = " breakfast  cereals ",
        });

        created.ProductGroupId.Should().Be(cereals.Id);
        _context.ProductGroups.Should().ContainSingle();
    }

    [Fact]
    public async Task A_group_saved_before_names_were_tidied_is_still_used()
    {
        var cereals = new ProductGroup { Id = Guid.NewGuid(), TenantId = _tenantId, Name = "Breakfast  Cereals " };
        _context.ProductGroups.Add(cereals);
        await _context.SaveChangesAsync();

        var created = await _products.CreateFromLookupAsync(new CreateProductFromLookupRequest
        {
            Name = "Granola",
            Category = "Breakfast cereals",
        });

        created.ProductGroupId.Should().Be(cereals.Id);
        _context.ProductGroups.Should().ContainSingle();
    }

    [Theory]
    [InlineData("   ")]
    [InlineData("\u0000\u200B")]
    [InlineData("\U000E0001\U000E0073")]
    [InlineData(101)]
    public async Task A_category_that_cannot_name_a_group_leaves_the_product_without_one(object category)
    {
        var created = await _products.CreateFromLookupAsync(new CreateProductFromLookupRequest
        {
            Name = "Granola",
            Category = category as string ?? new string('g', (int)category),
        });

        created.ProductGroupId.Should().BeNull();
        _context.ProductGroups.Should().BeEmpty();
    }

    [Fact]
    public async Task A_broken_character_on_its_own_names_no_group()
    {
        // A lone surrogate, in a Fact: InlineData strings can be stored as UTF-8, which would turn it
        // into U+FFFD before the test saw it.
        var created = await _products.CreateFromLookupAsync(new CreateProductFromLookupRequest
        {
            Name = "Granola",
            Category = "\uD800",
        });

        created.ProductGroupId.Should().BeNull();
        _context.ProductGroups.Should().BeEmpty();
    }

    [Fact]
    public async Task A_category_of_the_longest_group_name_still_names_one()
    {
        var created = await _products.CreateFromLookupAsync(new CreateProductFromLookupRequest
        {
            Name = "Granola",
            Category = new string('g', 100),
        });

        created.ProductGroupId.Should().NotBeNull();
    }

    private Product AddProduct(string name, string barcode)
    {
        var product = new Product
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            Name = name,
            LocationId = _pantry,
            QuantityUnitIdPurchase = _piece,
            QuantityUnitIdStock = _piece,
        };
        _context.Products.Add(product);
        _context.ProductBarcodes.Add(new ProductBarcode { Id = Guid.NewGuid(), TenantId = _tenantId, ProductId = product.Id, Barcode = barcode });
        _context.SaveChanges();
        return product;
    }

    /// <summary>A barcode the master catalog lists under its generic "Cola Soda".</summary>
    private void AddCatalogChild(string barcode, string? label = null)
    {
        var cola = new MasterProduct { Id = Guid.NewGuid(), Name = "Cola Soda", Category = "Beverages" };
        _context.MasterProducts.Add(cola);
        _context.MasterProductBarcodes.Add(new MasterProductBarcode
        {
            Id = Guid.NewGuid(),
            MasterProductId = cola.Id,
            Barcode = barcode,
            Note = label,
            IsChildCandidate = true,
        });
        _context.SaveChanges();
    }
}
