using Famick.HomeManagement.Core.DTOs.StoreIntegrations;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Core.Interfaces.Plugins;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Infrastructure.Services;
using Famick.HomeManagement.Plugin.Abstractions;
using Famick.HomeManagement.Plugin.Abstractions.Authentication;
using Famick.HomeManagement.Plugin.Abstractions.StoreIntegration;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;

namespace Famick.HomeManagement.Shared.Tests.Unit.Services;

/// <summary>
/// A store link whose token can't be renewed right now (the store throttles the refresh, or
/// doesn't answer in time) stays linked: the plugin list still loads, and product reads carry
/// on with the plugin's client credentials.
/// </summary>
public class StoreIntegrationTokenRenewalTests
{
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _locationId = Guid.NewGuid();
    private readonly Mock<ITenantProvider> _tenantProvider = new();
    private readonly Mock<IStoreIntegrationPlugin> _plugin = new();
    private readonly Mock<IOAuthClientAuthentication> _oauth;
    private readonly Mock<IPluginLoader> _loader = new();
    private readonly HomeManagementDbContext _db;
    private readonly List<string?> _tokensUsed = new();

    public enum Failure { Throttled, TimedOut, HttpClientTimeout, Unreachable, StoreError }

    private static Exception Make(Failure failure) => failure switch
    {
        Failure.Throttled => new StoreRateLimitException("kroger", "throttled", TimeSpan.FromSeconds(10)),
        Failure.TimedOut => new TimeoutException("Kroger token refresh did not complete within 10s."),
        // HttpClient reports its own timeout as a cancellation, with the request still live.
        Failure.HttpClientTimeout => new TaskCanceledException("The request was canceled.", new TimeoutException()),
        Failure.Unreachable => new HttpRequestException("Connection refused"),
        _ => new HttpRequestException("Failed to refresh token: ServiceUnavailable", null, System.Net.HttpStatusCode.ServiceUnavailable)
    };

    public StoreIntegrationTokenRenewalTests()
    {
        _tenantProvider.SetupGet(t => t.TenantId).Returns(_tenantId);
        _db = new HomeManagementDbContext(
            new DbContextOptionsBuilder<HomeManagementDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options,
            null);

        _oauth = _plugin.As<IOAuthClientAuthentication>();
        _plugin.SetupGet(p => p.PluginId).Returns("kroger");
        _plugin.SetupGet(p => p.DisplayName).Returns("Kroger");
        _plugin.SetupGet(p => p.Version).Returns("3.1.2");
        _plugin.SetupGet(p => p.IsAvailable).Returns(true);
        _plugin.SetupGet(p => p.Capabilities).Returns(new StoreIntegrationCapabilities { HasStoreProductLookup = true, HasShoppingCart = true });
        _loader.Setup(l => l.GetPlugin<IStoreIntegrationPlugin>("kroger")).Returns(_plugin.Object);
        _loader.SetupGet(l => l.Plugins).Returns(new List<IPlugin> { _plugin.Object });
    }

    private void RefreshThrows(Exception ex) =>
        _oauth
            .Setup(a => a.RefreshTokenAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(ex);

    private async Task LinkAsync(DateTime expiresAt)
    {
        _db.TenantIntegrationTokens.Add(new TenantIntegrationToken
        {
            Id = Guid.NewGuid(), TenantId = _tenantId, PluginId = "kroger",
            AccessToken = "user-token", RefreshToken = "refresh-token", ExpiresAt = expiresAt
        });
        _db.ShoppingLocations.Add(new ShoppingLocation
        {
            Id = _locationId, TenantId = _tenantId, Name = "Kroger", IntegrationType = "kroger", ExternalLocationId = "01400376"
        });
        await _db.SaveChangesAsync();
    }

    private StoreIntegrationService Service() => new(
        _db, _loader.Object, _tenantProvider.Object,
        new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())),
        Mock.Of<ILogger<StoreIntegrationService>>());

    private Task<List<StoreProductResult>> SearchMilk() =>
        Service().SearchProductsAtStoreAsync(_locationId, new StoreProductSearchRequest { Query = "milk" });

    private void StoreSearchAnswers(Func<string?, Task<List<StoreProductResult>>> answer) =>
        _plugin.Setup(p => p.SearchProductsAsync(It.IsAny<string?>(), "01400376", "milk", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns<string?, string?, string, int, CancellationToken>((token, _, _, _, _) =>
            {
                _tokensUsed.Add(token);
                return answer(token);
            });

    private bool LinkNeedsRelinking() =>
        _db.TenantIntegrationTokens.AsNoTracking().Single().RequiresReauth;

    [Theory]
    [InlineData(Failure.Throttled)]
    [InlineData(Failure.TimedOut)]
    [InlineData(Failure.HttpClientTimeout)]
    [InlineData(Failure.Unreachable)]
    [InlineData(Failure.StoreError)]
    public async Task PluginList_RenewalFails_StillLoadsAndKeepsTheLink(Failure failure)
    {
        await LinkAsync(expiresAt: DateTime.UtcNow.AddMinutes(-1));
        RefreshThrows(Make(failure));

        var info = (await Service().GetAvailablePluginsAsync()).Single();

        // The link is intact; the cart renews it on next use.
        info.CartLinked.Should().BeTrue();
        info.RequiresReauth.Should().BeFalse();
        LinkNeedsRelinking().Should().BeFalse();
        _oauth.Verify(a => a.RefreshTokenAsync("refresh-token", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task PluginList_RefreshTokenRejected_AsksForARelink()
    {
        await LinkAsync(expiresAt: DateTime.UtcNow.AddMinutes(-1));
        _oauth.Setup(a => a.RefreshTokenAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OAuthTokenResult.Fail("Failed to refresh token: BadRequest"));

        var info = (await Service().GetAvailablePluginsAsync()).Single();

        info.CartLinked.Should().BeFalse();
        info.RequiresReauth.Should().BeTrue();
        LinkNeedsRelinking().Should().BeTrue();
    }

    [Theory]
    [InlineData(Failure.Throttled)]
    [InlineData(Failure.TimedOut)]
    [InlineData(Failure.HttpClientTimeout)]
    [InlineData(Failure.Unreachable)]
    [InlineData(Failure.StoreError)]
    public async Task ProductRead_ExpiringTokenCantBeRenewed_ReadsWithClientCredentials(Failure failure)
    {
        await LinkAsync(expiresAt: DateTime.UtcNow.AddMinutes(1));
        RefreshThrows(Make(failure));
        StoreSearchAnswers(_ => Task.FromResult(new List<StoreProductResult> { new() { Name = "Whole Milk" } }));

        var results = await SearchMilk();

        results.Should().ContainSingle(r => r.Name == "Whole Milk");
        _tokensUsed.Should().Equal(new string?[] { null });
        LinkNeedsRelinking().Should().BeFalse();
        _oauth.Verify(a => a.RefreshTokenAsync("refresh-token", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(Failure.Throttled)]
    [InlineData(Failure.TimedOut)]
    [InlineData(Failure.HttpClientTimeout)]
    [InlineData(Failure.Unreachable)]
    [InlineData(Failure.StoreError)]
    public async Task ProductRead_RejectedTokenCantBeRenewed_ReadsWithClientCredentials(Failure failure)
    {
        await LinkAsync(expiresAt: DateTime.UtcNow.AddHours(1));
        RefreshThrows(Make(failure));
        StoreSearchAnswers(token => token == null
            ? Task.FromResult(new List<StoreProductResult> { new() { Name = "Whole Milk" } })
            : throw new StoreAuthenticationException("kroger", "Authentication failed: Unauthorized", 401));

        var results = await SearchMilk();

        results.Should().ContainSingle(r => r.Name == "Whole Milk");
        _tokensUsed.Should().Equal("user-token", null);
        LinkNeedsRelinking().Should().BeFalse();
        _oauth.Verify(a => a.RefreshTokenAsync("refresh-token", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ProductRead_CallerCancelsDuringRenewal_StaysACancellation()
    {
        await LinkAsync(expiresAt: DateTime.UtcNow.AddMinutes(1));
        using var caller = new CancellationTokenSource();
        _oauth.Setup(a => a.RefreshTokenAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await caller.CancelAsync();
                throw new OperationCanceledException(caller.Token);
            });

        var act = () => Service().SearchProductsAtStoreAsync(
            _locationId, new StoreProductSearchRequest { Query = "milk" }, caller.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        _oauth.Verify(a => a.RefreshTokenAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        _tokensUsed.Should().BeEmpty("nobody is waiting for the answer");
    }
}
