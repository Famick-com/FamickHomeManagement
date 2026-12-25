using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Infrastructure.Services;
using Famick.HomeManagement.Plugin.Abstractions.ProductLookup;
using Famick.HomeManagement.TestSupport.Containers;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace Famick.HomeManagement.Shared.Tests.Integration.Services;

/// <summary>
/// A household product added from the catalog has no pictures of its own, so search shows the
/// catalog's (#325). Against real Postgres, where name search runs as ILIKE.
/// </summary>
public class ProductSearchCatalogPicturePostgresTests(PostgresContainerFixture fixture)
    : IClassFixture<PostgresContainerFixture>
{
    private const string CatalogPicture = "https://example.test/catalog/picture.jpg";

    private HomeManagementDbContext ContextFor(Guid? tenantId)
    {
        var tenantProvider = new Mock<ITenantProvider>();
        tenantProvider.SetupGet(t => t.TenantId).Returns(tenantId);
        return new HomeManagementDbContext(
            new DbContextOptionsBuilder<HomeManagementDbContext>().UseNpgsql(fixture.ConnectionString).Options,
            tenantProvider.Object);
    }

    private ProductSearchService SearchFor(Guid tenantId, Guid masterId, Guid pictureId)
    {
        var tenantProvider = new Mock<ITenantProvider>();
        tenantProvider.SetupGet(t => t.TenantId).Returns(tenantId);
        var factory = new Mock<IDbContextFactory<HomeManagementDbContext>>();
        factory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ContextFor(tenantId));

        // Answers only for the catalog item's own picture, so a result has it only if search loaded both.
        var images = new Mock<IMasterProductImageResolver>();
        images.Setup(r => r.GetImageUrl(It.IsAny<string?>(), true, masterId, pictureId)).Returns(CatalogPicture);

        return new ProductSearchService(
            ContextFor(tenantId), factory.Object, Mock.Of<IFileUrlService>(), images.Object,
            new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())),
            tenantProvider.Object, NullLogger<ProductSearchService>.Instance);
    }

    /// <summary>
    /// A household with a product it added from a catalog item that has a picture, and has since
    /// renamed. Under the catalog's name, the search's own catalog query would load the item into the
    /// same context and EF would attach it to the product anyway, hiding a missing include.
    /// </summary>
    private async Task<(Guid TenantId, Guid MasterId, Guid PictureId, string Name)> SeedAsync(string? barcode = null)
    {
        // Names unique to each test, since the catalog is shared by every test on the container.
        var catalogName = "pic" + Guid.NewGuid().ToString("N")[..8] + " Peanut Butter";
        var name = catalogName + " jar";
        var tenantId = Guid.NewGuid();
        var masterId = Guid.NewGuid();
        var pictureId = Guid.NewGuid();
        await using (var seed = ContextFor(null))
        {
            seed.Tenants.Add(new Tenant { Id = tenantId, Name = "Catalog household" });
            seed.MasterProducts.Add(new MasterProduct
            {
                Id = masterId, Name = catalogName, Category = "Pantry",
                Images =
                {
                    new MasterProductImage
                    {
                        Id = pictureId, FileName = "picture.jpg", OriginalFileName = "picture.jpg",
                        ContentType = "image/jpeg", IsPrimary = true
                    }
                }
            });
            await seed.SaveChangesAsync();
        }

        await using var db = ContextFor(tenantId);
        var location = new Location { Id = Guid.NewGuid(), TenantId = tenantId, Name = "Pantry" };
        var unit = new QuantityUnit { Id = Guid.NewGuid(), TenantId = tenantId, Name = "Jar", NamePlural = "Jars" };
        var product = new Product
        {
            Id = Guid.NewGuid(), TenantId = tenantId, Name = name, MasterProductId = masterId,
            LocationId = location.Id, QuantityUnitIdPurchase = unit.Id, QuantityUnitIdStock = unit.Id,
            IsActive = true, OverriddenFields = "[]"
        };
        db.Locations.Add(location);
        db.QuantityUnits.Add(unit);
        db.Products.Add(product);
        if (barcode != null)
            db.ProductBarcodes.Add(new ProductBarcode { Id = Guid.NewGuid(), TenantId = tenantId, ProductId = product.Id, Barcode = barcode });
        await db.SaveChangesAsync();
        return (tenantId, masterId, pictureId, name);
    }

    [Fact]
    public async Task Autocomplete_shows_the_catalog_picture_for_a_product_added_from_the_catalog()
    {
        var (tenantId, masterId, pictureId, name) = await SeedAsync();

        var results = await SearchFor(tenantId, masterId, pictureId).AutocompleteAsync(name);

        var result = results.Should().ContainSingle().Subject;
        result.IsMasterProduct.Should().BeFalse("the household's own product, not the catalog item it came from");
        result.PrimaryImageUrl.Should().Be(CatalogPicture);
    }

    [Fact]
    public async Task A_lookup_by_name_shows_the_catalog_picture()
    {
        var (tenantId, masterId, pictureId, name) = await SeedAsync();

        var results = await SearchFor(tenantId, masterId, pictureId).SearchLocalForLookupAsync(name, 10);

        ShouldShowTheCatalogPicture(results.Should().ContainSingle().Subject);
    }

    [Fact]
    public async Task A_lookup_by_barcode_shows_the_catalog_picture()
    {
        var (tenantId, masterId, pictureId, _) = await SeedAsync("036000291452");

        var results = await SearchFor(tenantId, masterId, pictureId).SearchLocalForLookupAsync("036000291452", 10);

        ShouldShowTheCatalogPicture(results.Should().ContainSingle().Subject);
    }

    private static void ShouldShowTheCatalogPicture(ProductLookupResult result)
    {
        result.ImageUrl.Should().NotBeNull();
        result.ImageUrl!.ImageUrl.Should().Be(CatalogPicture);
        result.ThumbnailUrl.Should().NotBeNull();
        result.ThumbnailUrl!.ImageUrl.Should().Be(CatalogPicture);
    }
}
