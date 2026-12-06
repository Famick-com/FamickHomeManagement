using System.Reflection;
using Famick.HomeManagement.Core.DTOs.Devices;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Web.Shared.Controllers;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Famick.HomeManagement.Shared.Tests.Unit.Controllers;

/// <summary>
/// What a member approving a device is told, and the size of request the anonymous endpoints take.
/// </summary>
public class DeviceAuthApiControllerTests
{
    private readonly Mock<IHouseholdDeviceService> _devices = new();
    private readonly Mock<ITenantProvider> _tenant = new();
    private readonly DeviceAuthApiController _controller;

    public DeviceAuthApiControllerTests()
    {
        _tenant.SetupGet(t => t.TenantId).Returns(Guid.NewGuid());
        _tenant.SetupGet(t => t.UserId).Returns(Guid.NewGuid());
        _controller = new DeviceAuthApiController(_devices.Object, _tenant.Object, NullLogger<DeviceAuthApiController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
    }

    private Task<IActionResult> ApproveAnswering(DeviceApprovalResult result)
    {
        _devices.Setup(d => d.ApproveAsync("BCDF-GHJK", It.IsAny<Guid>(), It.IsAny<Guid>(), null, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(result);
        return _controller.Approve(new ApproveDeviceRequest { UserCode = "BCDF-GHJK" }, CancellationToken.None);
    }

    [Fact]
    public async Task A_full_household_is_told_to_remove_a_device_first()
    {
        var result = await ApproveAnswering(DeviceApprovalResult.HouseholdFull);

        var conflict = result.Should().BeOfType<ConflictObjectResult>().Subject;
        conflict.Value!.GetType().GetProperty("error_message")!.GetValue(conflict.Value).Should()
            .BeOfType<string>().Which.Should().Contain("Settings");
    }

    [Fact]
    public async Task A_code_that_is_not_waiting_is_not_found()
    {
        (await ApproveAnswering(DeviceApprovalResult.NotWaiting)).Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task An_approval_is_no_content()
    {
        (await ApproveAnswering(DeviceApprovalResult.Approved)).Should().BeOfType<NoContentResult>();
    }

    [Theory]
    [InlineData(nameof(DeviceAuthApiController.Code))]
    [InlineData(nameof(DeviceAuthApiController.Token))]
    public void The_anonymous_endpoints_take_only_a_small_body(string action)
    {
        typeof(DeviceAuthApiController).GetMethod(action)!.GetCustomAttribute<RequestSizeLimitAttribute>()
            .Should().NotBeNull();
    }
}
