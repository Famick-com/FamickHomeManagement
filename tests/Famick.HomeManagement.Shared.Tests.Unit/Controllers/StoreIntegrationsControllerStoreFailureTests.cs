using Famick.HomeManagement.Core.DTOs.StoreIntegrations;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Core.Interfaces.Plugins;
using Famick.HomeManagement.Plugin.Abstractions.StoreIntegration;
using Famick.HomeManagement.Web.Shared.Controllers.v1;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;

namespace Famick.HomeManagement.Shared.Tests.Unit.Controllers;

/// <summary>
/// A store that throttles or doesn't answer in time is a temporary condition: 429 with the
/// store's Retry-After, or 504.
/// </summary>
public class StoreIntegrationsControllerStoreFailureTests
{
    private readonly Mock<IStoreIntegrationService> _serviceMock = new();
    private readonly StoreIntegrationsController _controller;

    private readonly Guid _locationId = Guid.NewGuid();
    private readonly Guid _productId = Guid.NewGuid();

    public StoreIntegrationsControllerStoreFailureTests()
    {
        var tenantProviderMock = new Mock<ITenantProvider>();
        tenantProviderMock.Setup(t => t.TenantId).Returns(Guid.NewGuid());

        _controller = new StoreIntegrationsController(
            _serviceMock.Object,
            new Mock<ITenantService>().Object,
            tenantProviderMock.Object,
            new Mock<ILogger<StoreIntegrationsController>>().Object)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
    }

    public enum Endpoint { SearchStores, SearchProductsAtStore, RefreshProductMetadata }

    public static TheoryData<Endpoint> Endpoints => new()
    {
        Endpoint.SearchStores, Endpoint.SearchProductsAtStore, Endpoint.RefreshProductMetadata
    };

    private void StoreThrows(Exception ex)
    {
        _serviceMock
            .Setup(s => s.SearchStoresAsync(It.IsAny<StoreSearchRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(ex);
        _serviceMock
            .Setup(s => s.SearchProductsAtStoreAsync(
                _locationId, It.IsAny<StoreProductSearchRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(ex);
        _serviceMock
            .Setup(s => s.RefreshProductMetadataAsync(_productId, _locationId, It.IsAny<CancellationToken>()))
            .ThrowsAsync(ex);
    }

    private Task<IActionResult> Call(Endpoint endpoint, CancellationToken ct = default) => endpoint switch
    {
        Endpoint.SearchStores => _controller.SearchStores(
            new StoreSearchRequest { PluginId = "kroger", ZipCode = "45202" }, ct),
        Endpoint.SearchProductsAtStore => _controller.SearchProductsAtStore(
            _locationId, new StoreProductSearchRequest { Query = "milk" }, ct),
        Endpoint.RefreshProductMetadata => _controller.RefreshProductMetadata(
            _productId, _locationId, ct),
        _ => throw new ArgumentOutOfRangeException(nameof(endpoint))
    };

    [Theory]
    [MemberData(nameof(Endpoints))]
    public async Task Throttled_Returns429WithTheStoresRetryAfter(Endpoint endpoint)
    {
        StoreThrows(new StoreRateLimitException("kroger", "throttled", TimeSpan.FromSeconds(2.4)));

        var result = await Call(endpoint);

        result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status429TooManyRequests);
        // Rounded up: rounding down would tell the caller to retry while still throttled.
        _controller.Response.Headers.RetryAfter.ToString().Should().Be("3");
    }

    public static TheoryData<Endpoint, int, string> OutOfRangeRetryAfters => new()
    {
        // From outside, so bounded: an hour at most, and never "retry now".
        { Endpoint.SearchProductsAtStore, int.MaxValue, "3600" },
        { Endpoint.SearchProductsAtStore, 365 * 24 * 3600, "3600" },
        { Endpoint.SearchProductsAtStore, 0, "1" },
        { Endpoint.SearchStores, int.MaxValue, "3600" },
        { Endpoint.RefreshProductMetadata, 0, "1" }
    };

    [Theory]
    [MemberData(nameof(OutOfRangeRetryAfters))]
    public async Task Throttled_BoundsTheStoresRetryAfter(Endpoint endpoint, int seconds, string expected)
    {
        StoreThrows(new StoreRateLimitException("kroger", "throttled", TimeSpan.FromSeconds(seconds)));

        await Call(endpoint);

        _controller.Response.Headers.RetryAfter.ToString().Should().Be(expected);
    }

    [Fact]
    public async Task Throttled_TheLongestRetryAfterATimeSpanHolds_IsBounded()
    {
        StoreThrows(new StoreRateLimitException("kroger", "throttled", TimeSpan.MaxValue));

        await Call(Endpoint.SearchProductsAtStore);

        _controller.Response.Headers.RetryAfter.ToString().Should().Be("3600");
    }

    [Theory]
    [MemberData(nameof(Endpoints))]
    public async Task Throttled_WithoutRetryAfter_OmitsTheHeader(Endpoint endpoint)
    {
        StoreThrows(new StoreRateLimitException("kroger", "throttled"));

        var result = await Call(endpoint);

        result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status429TooManyRequests);
        _controller.Response.Headers.Should().NotContainKey("Retry-After");
    }

    [Theory]
    [MemberData(nameof(Endpoints))]
    public async Task StoreTimeout_Returns504(Endpoint endpoint)
    {
        StoreThrows(new TimeoutException("Kroger request did not complete within 10s."));

        var result = await Call(endpoint);

        result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status504GatewayTimeout);
    }

    [Theory]
    [MemberData(nameof(Endpoints))]
    public async Task UntranslatedHttpClientTimeout_Returns504(Endpoint endpoint)
    {
        // HttpClient reports its own timeout as a cancellation, with the request still live.
        StoreThrows(new TaskCanceledException("The request was canceled.", new TimeoutException()));

        var result = await Call(endpoint);

        result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status504GatewayTimeout);
    }

    [Theory]
    [MemberData(nameof(Endpoints))]
    public async Task CallerCancellation_IsNotConvertedIntoAResponse(Endpoint endpoint)
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        StoreThrows(new OperationCanceledException(cancelled.Token));

        var act = () => Call(endpoint, cancelled.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [MemberData(nameof(Endpoints))]
    public async Task OtherStoreFailure_StillReturns400(Endpoint endpoint)
    {
        StoreThrows(new InvalidOperationException("Store request failed"));

        var result = await Call(endpoint);

        result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [Fact]
    public async Task SearchStores_LatitudeWithoutLongitude_IsAValidationError()
    {
        var result = await _controller.SearchStores(
            new StoreSearchRequest { PluginId = "kroger", Latitude = 39.1 }, CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
        _serviceMock.Verify(
            s => s.SearchStoresAsync(It.IsAny<StoreSearchRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
