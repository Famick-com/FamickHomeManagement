using Famick.HomeManagement.Core.DTOs.ShoppingLists;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Core.Interfaces.Plugins;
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
/// Sending to the store's cart renews the link's token first. When the service reports that the
/// store throttled that renewal, didn't answer it in time, or couldn't be reached, the endpoint
/// answers 429, 504 or 502. (Failures of the cart call itself come back per item in the result.)
/// </summary>
public class ShoppingListsControllerSendToCartTests
{
    private readonly Mock<IShoppingListService> _shoppingListServiceMock = new();
    private readonly ShoppingListsController _controller;

    private readonly Guid _listId = Guid.NewGuid();
    private readonly Guid _itemId = Guid.NewGuid();

    public ShoppingListsControllerSendToCartTests()
    {
        var tenantProviderMock = new Mock<ITenantProvider>();
        tenantProviderMock.Setup(t => t.TenantId).Returns(Guid.NewGuid());

        _controller = new ShoppingListsController(
            _shoppingListServiceMock.Object,
            new Mock<IStoreIntegrationService>().Object,
            new Mock<IProductSearchService>().Object,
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
    }

    public enum Endpoint { SendToCart, SendChildToCart }

    private void StoreThrows(Exception ex)
    {
        _shoppingListServiceMock
            .Setup(s => s.SendToCartAsync(_listId, It.IsAny<SendToCartRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(ex);
        _shoppingListServiceMock
            .Setup(s => s.SendChildToCartAsync(_listId, _itemId, It.IsAny<SendChildToCartRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(ex);
    }

    private Task<IActionResult> Call(Endpoint endpoint, CancellationToken ct = default) => endpoint switch
    {
        Endpoint.SendToCart => _controller.SendToCart(_listId, new SendToCartRequest(), ct),
        _ => _controller.SendChildToCart(_listId, _itemId, new SendChildToCartRequest(), ct)
    };

    [Theory]
    [InlineData(Endpoint.SendToCart)]
    [InlineData(Endpoint.SendChildToCart)]
    public async Task Throttled_Returns429WithTheStoresRetryAfter(Endpoint endpoint)
    {
        StoreThrows(new StoreRateLimitException("kroger", "throttled", TimeSpan.FromSeconds(10)));

        var result = await Call(endpoint);

        result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status429TooManyRequests);
        _controller.Response.Headers.RetryAfter.ToString().Should().Be("10");
    }

    [Theory]
    [InlineData(Endpoint.SendToCart)]
    [InlineData(Endpoint.SendChildToCart)]
    public async Task TimedOut_Returns504(Endpoint endpoint)
    {
        StoreThrows(new TimeoutException("Kroger token refresh did not complete within 10s."));

        var result = await Call(endpoint);

        result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status504GatewayTimeout);
    }

    [Theory]
    [InlineData(Endpoint.SendToCart)]
    [InlineData(Endpoint.SendChildToCart)]
    public async Task UntranslatedHttpClientTimeout_Returns504(Endpoint endpoint)
    {
        // HttpClient reports its own timeout as a cancellation, with the request still live.
        StoreThrows(new TaskCanceledException("The request was canceled.", new TimeoutException()));

        var result = await Call(endpoint);

        result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status504GatewayTimeout);
    }

    [Theory]
    [InlineData(Endpoint.SendToCart)]
    [InlineData(Endpoint.SendChildToCart)]
    public async Task StoreUnreachable_Returns502(Endpoint endpoint)
    {
        StoreThrows(new HttpRequestException("Connection refused"));

        var result = await Call(endpoint);

        result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status502BadGateway);
    }

    [Theory]
    [InlineData(Endpoint.SendToCart)]
    [InlineData(Endpoint.SendChildToCart)]
    public async Task CallerCancellation_IsNotConvertedIntoAResponse(Endpoint endpoint)
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        StoreThrows(new OperationCanceledException(cancelled.Token));

        var act = () => Call(endpoint, cancelled.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }
}
