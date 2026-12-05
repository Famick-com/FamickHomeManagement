using System.Reflection;
using Famick.HomeManagement.Core.DTOs.Devices;
using Famick.HomeManagement.UI.Localization;
using Famick.HomeManagement.UI.Pages.Settings;
using Famick.HomeManagement.UI.Services;
using FluentAssertions;
using Moq;

namespace Famick.HomeManagement.Tests.Unit.Pages;

/// <summary>
/// Approving a TV at <c>/link</c>: the code from its QR link is looked up on arrival, an answer is
/// sent once however quickly it is clicked again, and an expired code starts the member over.
/// </summary>
public class LinkDevicePageTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private const string PendingEndpoint = "api/auth/device/pending/BCDF-GHJK";

    private readonly Mock<IApiClient> _api = new();
    private readonly LinkDevice _page = new();

    public LinkDevicePageTests()
    {
        var localizer = new Mock<ILocalizer>();
        localizer.Setup(l => l[It.IsAny<string>()]).Returns<string>(key => key);
        localizer.Setup(l => l[It.IsAny<string>(), It.IsAny<object[]>()]).Returns<string, object[]>((key, _) => key);
        Inject("ApiClient", _api.Object);
        Inject("L", localizer.Object);
        typeof(LinkDevice).GetProperty("CanEdit", Private)!.SetValue(_page, true);

        _api.Setup(a => a.GetAsync<PendingDeviceDto>(PendingEndpoint))
            .ReturnsAsync(ApiResult<PendingDeviceDto>.Success(new PendingDeviceDto { UserCode = "BCDF-GHJK", DeviceName = "Apple TV" }));
    }

    private void Inject(string name, object value) =>
        typeof(LinkDevice).GetProperty(name, Private)!.SetValue(_page, value);

    private Task Call(string method) =>
        (Task)typeof(LinkDevice).GetMethod(method, Private)!.Invoke(_page, null)!;

    private T Field<T>(string name) => (T)typeof(LinkDevice).GetField(name, Private)!.GetValue(_page)!;

    private void SetField(string name, object? value) => typeof(LinkDevice).GetField(name, Private)!.SetValue(_page, value);

    private LinkDevice.Step Step => Field<LinkDevice.Step>("_step");

    private async Task ArriveWithCodeAsync()
    {
        _page.Code = "BCDF-GHJK";
        await Call("OnInitializedAsync");
    }

    [Fact]
    public async Task A_code_from_the_QR_link_is_looked_up_on_arrival()
    {
        await ArriveWithCodeAsync();

        Step.Should().Be(LinkDevice.Step.Review);
        Field<string>("_name").Should().Be("Apple TV", "the name the device asked for is the default");
    }

    [Fact]
    public async Task A_code_that_is_not_waiting_says_so_and_stays_on_the_code()
    {
        _api.Setup(a => a.GetAsync<PendingDeviceDto>(PendingEndpoint))
            .ReturnsAsync(ApiResult<PendingDeviceDto>.Failure("Not found", 404));

        await ArriveWithCodeAsync();

        Step.Should().Be(LinkDevice.Step.Enter);
        Field<string>("_problem").Should().Be("devices.link.notWaiting");
    }

    [Fact]
    public async Task An_unreachable_server_on_arrival_says_so_and_stays_on_the_code()
    {
        _api.Setup(a => a.GetAsync<PendingDeviceDto>(PendingEndpoint)).ThrowsAsync(new HttpRequestException());

        await ArriveWithCodeAsync();

        Step.Should().Be(LinkDevice.Step.Enter);
        Field<string>("_problem").Should().Be("common.error");
        Field<bool>("_busy").Should().BeFalse();
    }

    [Fact]
    public async Task A_second_approve_while_the_first_is_sent_is_ignored()
    {
        await ArriveWithCodeAsync();
        SetField("_name", "  Den TV  ");
        var answer = new TaskCompletionSource<ApiResult>();
        ApproveDeviceRequest? sent = null;
        _api.Setup(a => a.PostAsync("api/auth/device/approve", It.IsAny<ApproveDeviceRequest>()))
            .Callback<string, ApproveDeviceRequest>((_, request) => sent = request)
            .Returns(answer.Task);

        var first = Call("ApproveAsync");
        var second = Call("ApproveAsync");
        answer.SetResult(ApiResult.Success());
        await Task.WhenAll(first, second);

        _api.Verify(a => a.PostAsync(It.IsAny<string>(), It.IsAny<ApproveDeviceRequest>()), Times.Once);
        sent!.UserCode.Should().Be("BCDF-GHJK");
        sent.Name.Should().Be("Den TV");
        Step.Should().Be(LinkDevice.Step.Approved);
        Field<string>("_approvedName").Should().Be("Den TV");
    }

    [Fact]
    public async Task A_blank_name_keeps_the_one_the_device_asked_for()
    {
        await ArriveWithCodeAsync();
        SetField("_name", "   ");
        ApproveDeviceRequest? sent = null;
        _api.Setup(a => a.PostAsync("api/auth/device/approve", It.IsAny<ApproveDeviceRequest>()))
            .Callback<string, ApproveDeviceRequest>((_, request) => sent = request)
            .ReturnsAsync(ApiResult.Success());

        await Call("ApproveAsync");

        sent!.Name.Should().BeNull("the server keeps the device's own name when none is given");
        Field<string>("_approvedName").Should().Be("Apple TV");
    }

    [Fact]
    public async Task A_code_that_expired_while_open_starts_the_member_over()
    {
        await ArriveWithCodeAsync();
        _api.Setup(a => a.PostAsync("api/auth/device/approve", It.IsAny<ApproveDeviceRequest>()))
            .ReturnsAsync(ApiResult.Failure("Not found", 404));

        await Call("ApproveAsync");

        Step.Should().Be(LinkDevice.Step.Enter);
        Field<PendingDeviceDto?>("_pending").Should().BeNull();
        Field<string>("_problem").Should().Be("devices.link.notWaiting");
    }

    [Fact]
    public async Task A_cancelled_step_up_leaves_the_device_to_approve_again()
    {
        await ArriveWithCodeAsync();
        _api.Setup(a => a.PostAsync("api/auth/device/approve", It.IsAny<ApproveDeviceRequest>()))
            .ReturnsAsync(ApiResult.FailureWithCode("Step-up authentication required", "STEP_UP_REQUIRED", 403));

        await Call("ApproveAsync");

        Step.Should().Be(LinkDevice.Step.Review);
        Field<string>("_problem").Should().Be("devices.link.confirmToApprove");
        Field<bool>("_busy").Should().BeFalse();
    }

    [Fact]
    public async Task Deny_refuses_the_code_shown()
    {
        await ArriveWithCodeAsync();
        DenyDeviceRequest? sent = null;
        _api.Setup(a => a.PostAsync("api/auth/device/deny", It.IsAny<DenyDeviceRequest>()))
            .Callback<string, DenyDeviceRequest>((_, request) => sent = request)
            .ReturnsAsync(ApiResult.Success());

        await Call("DenyAsync");

        sent!.UserCode.Should().Be("BCDF-GHJK");
        Step.Should().Be(LinkDevice.Step.Denied);
        _api.Verify(a => a.PostAsync(It.IsAny<string>(), It.IsAny<ApproveDeviceRequest>()), Times.Never);
    }
}
