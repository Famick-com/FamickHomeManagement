using Famick.HomeManagement.Core.DTOs.ShoppingLists;
using Famick.HomeManagement.Core.DTOs.StoreIntegrations;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Core.Interfaces.Plugins;
using Famick.HomeManagement.Infrastructure.Services;
using Famick.HomeManagement.Plugin.Abstractions.ProductLookup;
using Famick.HomeManagement.Plugin.Abstractions.StoreIntegration;
using Famick.HomeManagement.Web.Shared.Controllers.v1;
using FluentAssertions;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;

namespace Famick.HomeManagement.Shared.Tests.Unit.Controllers;

/// <summary>
/// A list's product search leads with its store, and falls back to the household's products and
/// the catalog when the store can't answer: throttled, slow, or failing.
/// </summary>
public class ShoppingListsControllerSearchProductsTests
{
    private readonly Mock<IShoppingListService> _shoppingListServiceMock = new();
    private readonly Mock<IStoreIntegrationService> _storeIntegrationServiceMock = new();
    private readonly Mock<IProductSearchService> _productSearchServiceMock = new();
    private readonly ShoppingListsController _controller;

    private readonly Guid _listId = Guid.NewGuid();
    private readonly Guid _locationId = Guid.NewGuid();

    public ShoppingListsControllerSearchProductsTests()
    {
        var tenantProviderMock = new Mock<ITenantProvider>();
        tenantProviderMock.Setup(t => t.TenantId).Returns(Guid.NewGuid());

        _controller = new ShoppingListsController(
            _shoppingListServiceMock.Object,
            _storeIntegrationServiceMock.Object,
            _productSearchServiceMock.Object,
            new Mock<IValidator<CreateShoppingListRequest>>().Object,
            new Mock<IValidator<UpdateShoppingListRequest>>().Object,
            new Mock<IValidator<AddShoppingListItemRequest>>().Object,
            new Mock<IValidator<UpdateShoppingListItemRequest>>().Object,
            new Mock<IValidator<AddToShoppingListRequest>>().Object,
            tenantProviderMock.Object,
            new Mock<ILogger<ShoppingListsController>>().Object)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        _shoppingListServiceMock
            .Setup(s => s.GetListByIdAsync(_listId, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ShoppingListDto { Id = _listId, ShoppingLocationId = _locationId });

        _productSearchServiceMock
            .Setup(s => s.SearchLocalForLookupAsync("milk", 10, It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new ProductLookupResult
                {
                    Name = "Whole Milk",
                    DataSources = new() { { ProductSearchService.LocalProductsDataSource, Guid.NewGuid().ToString() } }
                }
            ]);
    }

    public enum Failure { Throttled, TimedOut, HttpClientTimeout, Failed }

    private static Exception Make(Failure failure) => failure switch
    {
        Failure.Throttled => new StoreRateLimitException("kroger", "throttled", TimeSpan.FromSeconds(30)),
        Failure.TimedOut => new TimeoutException("Kroger product search did not complete within 10s."),
        // HttpClient reports its own timeout as a cancellation, with the request still live.
        Failure.HttpClientTimeout => new TaskCanceledException("The request was canceled.", new TimeoutException()),
        Failure.Failed => new InvalidOperationException("Store search failed"),
        _ => throw new ArgumentOutOfRangeException(nameof(failure))
    };

    private void StoreSearchThrows(Exception ex) =>
        _storeIntegrationServiceMock
            .Setup(s => s.SearchProductsAtStoreAsync(
                _locationId, It.IsAny<StoreProductSearchRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(ex);

    [Theory]
    [InlineData(Failure.Throttled)]
    [InlineData(Failure.TimedOut)]
    [InlineData(Failure.HttpClientTimeout)]
    [InlineData(Failure.Failed)]
    public async Task StoreCantAnswer_FallsBackToTheHouseholdsProducts(Failure failure)
    {
        StoreSearchThrows(Make(failure));

        var result = await _controller.SearchProducts(_listId, "milk", CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeAssignableTo<List<ShoppingListProductSearchResult>>()
            .Which.Should().ContainSingle(r => r.Name == "Whole Milk" && r.IsLocalProduct);
    }

    [Fact]
    public async Task CallerCancellation_IsNotConvertedIntoAFallback()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        StoreSearchThrows(new OperationCanceledException(cancelled.Token));

        var act = () => _controller.SearchProducts(_listId, "milk", cancelled.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }
}
