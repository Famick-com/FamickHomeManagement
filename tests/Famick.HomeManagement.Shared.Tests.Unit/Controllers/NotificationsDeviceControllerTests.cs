using System.Security.Claims;
using Famick.HomeManagement.Core.DTOs.Notifications;
using Famick.HomeManagement.Core.Exceptions;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.Web.Shared.Controllers.v1;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Famick.HomeManagement.Shared.Tests.Unit.Controllers;

public class NotificationsDeviceControllerTests
{
    private readonly Guid _userId = Guid.NewGuid();
    private readonly Guid _session = Guid.NewGuid();
    private readonly Mock<INotificationService> _notifications = new();
    private readonly NotificationsController _controller;

    private static readonly RegisterDeviceTokenRequest Phone = new() { Token = "a-phone", Platform = DevicePlatform.iOS };

    public NotificationsDeviceControllerTests()
    {
        var tenantProvider = new Mock<ITenantProvider>();
        tenantProvider.Setup(t => t.UserId).Returns(_userId);
        _controller = new NotificationsController(
            _notifications.Object, Mock.Of<IUnsubscribeTokenService>(), Mock.Of<IUpcomingReminderService>(),
            tenantProvider.Object, NullLogger<NotificationsController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim("sub", _userId.ToString()), new Claim("sid", _session.ToString())], "test"))
                }
            }
        };
    }

    [Fact]
    public async Task A_device_is_registered_for_the_session_in_the_callers_token()
    {
        _notifications.Setup(n => n.RegisterDeviceTokenAsync(_userId, _session, Phone, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeviceTokenDto { Id = Guid.NewGuid() });

        var result = await _controller.RegisterDevice(Phone, CancellationToken.None);

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(201);
    }

    [Fact]
    public async Task A_session_that_has_signed_out_is_told_so()
    {
        _notifications.Setup(n => n.RegisterDeviceTokenAsync(_userId, _session, Phone, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new SessionEndedException());

        var result = await _controller.RegisterDevice(Phone, CancellationToken.None);

        result.Should().BeOfType<UnauthorizedObjectResult>();
    }

    [Fact]
    public async Task A_token_that_names_no_session_is_told_to_sign_in_again()
    {
        _controller.ControllerContext.HttpContext.User =
            new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", _userId.ToString())], "test"));

        var result = await _controller.RegisterDevice(Phone, CancellationToken.None);

        result.Should().BeOfType<UnauthorizedObjectResult>();
        _notifications.Verify(n => n.RegisterDeviceTokenAsync(
            It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<RegisterDeviceTokenRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_busy_lock_asks_the_device_to_retry()
    {
        _notifications.Setup(n => n.RegisterDeviceTokenAsync(_userId, _session, Phone, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new LockAcquisitionTimeoutException(_userId, TimeSpan.FromSeconds(5)));

        var result = await _controller.RegisterDevice(Phone, CancellationToken.None);

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(503);
    }
}
