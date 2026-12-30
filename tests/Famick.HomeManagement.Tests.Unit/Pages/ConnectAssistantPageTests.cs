using System.Reflection;
using Famick.HomeManagement.Core.DTOs.OAuth;
using Famick.HomeManagement.UI.Localization;
using Famick.HomeManagement.UI.Pages.Authentication;
using Famick.HomeManagement.UI.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Moq;

namespace Famick.HomeManagement.Tests.Unit.Pages;

/// <summary>
/// Answering an assistant at <c>/connect</c>: what is offered follows the member and the request,
/// and the browser goes where the server says, once.
/// </summary>
public class ConnectAssistantPageTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private const string RequestId = "aB3-_x";
    private const string ContinueUrl = "/oauth/authorize?client_id=x&approval=ticket";

    private readonly Mock<IApiClient> _api = new();
    private readonly RecordingNavigation _navigation = new();
    private readonly ConnectAssistant _page = new() { RequestId = RequestId };
    private ApproveConnectionRequest? _approved;
    private DenyConnectionRequest? _denied;

    public ConnectAssistantPageTests()
    {
        var localizer = new Mock<ILocalizer>();
        localizer.Setup(l => l[It.IsAny<string>()]).Returns<string>(key => key);
        Inject("ApiClient", _api.Object);
        Inject("L", localizer.Object);
        Inject("Navigation", _navigation);
        Answer(ApiResult<ConnectionAnswerDto>.Success(new ConnectionAnswerDto { ContinueUrl = ContinueUrl }));
        _api.Setup(a => a.PostAsync<DenyConnectionRequest, ConnectionAnswerDto>("api/auth/connect/deny", It.IsAny<DenyConnectionRequest>()))
            .Callback<string, DenyConnectionRequest>((_, request) => _denied = request)
            .ReturnsAsync(ApiResult<ConnectionAnswerDto>.Success(new ConnectionAnswerDto { ContinueUrl = ContinueUrl }));
    }

    private void Inject(string name, object value) =>
        typeof(ConnectAssistant).GetProperty(name, Private)!.SetValue(_page, value);

    private Task Call(string method) => (Task)typeof(ConnectAssistant).GetMethod(method, Private)!.Invoke(_page, null)!;

    private T Field<T>(string name) => (T)typeof(ConnectAssistant).GetField(name, Private)!.GetValue(_page)!;

    private void Choose(bool write) => typeof(ConnectAssistant).GetField("_allowWrite", Private)!.SetValue(_page, write);

    private ConnectAssistant.Step Step => Field<ConnectAssistant.Step>("_step");

    private void Answer(ApiResult<ConnectionAnswerDto> result) =>
        _api.Setup(a => a.PostAsync<ApproveConnectionRequest, ConnectionAnswerDto>("api/auth/connect/approve", It.IsAny<ApproveConnectionRequest>()))
            .Callback<string, ApproveConnectionRequest>((_, request) => _approved = request)
            .ReturnsAsync(result);

    private async Task ArriveAsync(bool writeRequested = true, bool mayWrite = true, bool readOnlyByDefault = false)
    {
        _api.Setup(a => a.GetAsync<PendingConnectionDto>($"api/auth/connect/pending/{RequestId}"))
            .ReturnsAsync(ApiResult<PendingConnectionDto>.Success(new PendingConnectionDto
            {
                ClientName = "Assistant", ReturnsTo = "https://assistant.example", HouseholdName = "Home", PlanIncluded = true,
                WriteRequested = writeRequested, MayAllowWrite = mayWrite, ReadOnlyByDefault = readOnlyByDefault
            }));
        await Call("OnInitializedAsync");
        Step.Should().Be(ConnectAssistant.Step.Review);
    }

    [Theory]
    [InlineData(true, true, false, true)]
    [InlineData(true, true, true, false)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    public async Task What_is_chosen_first_follows_the_request_the_role_and_the_assistant(
        bool writeRequested, bool mayWrite, bool readOnlyByDefault, bool write)
    {
        await ArriveAsync(writeRequested, mayWrite, readOnlyByDefault);

        await Call("AllowAsync");

        _approved!.RequestId.Should().Be(RequestId);
        _approved.AllowWrite.Should().Be(write);
    }

    [Fact]
    public async Task Read_only_can_be_chosen_when_changes_were_asked_for()
    {
        await ArriveAsync();
        Choose(write: false);

        await Call("AllowAsync");

        _approved!.AllowWrite.Should().BeFalse();
    }

    [Fact]
    public async Task Allowing_sends_the_browser_on_with_a_full_load_that_replaces_the_page()
    {
        await ArriveAsync();

        await Call("AllowAsync");
        await Call("AllowAsync");

        Step.Should().Be(ConnectAssistant.Step.Answered);
        _navigation.Went.Should().ContainSingle().Which.Should().Be((ContinueUrl[1..], true, true));
    }

    [Fact]
    public async Task Cancel_refuses_and_goes_back_to_the_assistant()
    {
        await ArriveAsync();

        await Call("CancelAsync");

        _denied!.RequestId.Should().Be(RequestId);
        _approved.Should().BeNull();
        _navigation.Went.Should().ContainSingle().Which.Should().Be((ContinueUrl[1..], true, true));
    }

    [Fact]
    public async Task A_cancelled_step_up_leaves_the_request_to_answer_again()
    {
        await ArriveAsync();
        Answer(ApiResult<ConnectionAnswerDto>.FailureWithCode("Step-up authentication required", "STEP_UP_REQUIRED", 403));

        await Call("AllowAsync");

        Step.Should().Be(ConnectAssistant.Step.Review);
        Field<string>("_problem").Should().Be("connect.confirmToAllow");
        Field<bool>("_busy").Should().BeFalse();
        _navigation.Went.Should().BeEmpty();
    }

    [Fact]
    public async Task A_request_that_expired_while_open_can_no_longer_be_answered()
    {
        await ArriveAsync();
        Answer(ApiResult<ConnectionAnswerDto>.Failure("Not found", 404));

        await Call("AllowAsync");

        Step.Should().Be(ConnectAssistant.Step.Unavailable);
        Field<string>("_problem").Should().Be("connect.notWaiting");
    }

    [Fact]
    public async Task Opening_the_page_without_a_request_says_so()
    {
        _page.RequestId = null;

        await Call("OnInitializedAsync");

        Step.Should().Be(ConnectAssistant.Step.Unavailable);
        _api.VerifyNoOtherCalls();
    }

    private sealed class RecordingNavigation : NavigationManager
    {
        public RecordingNavigation() => Initialize("https://home.example.com/", "https://home.example.com/connect");

        public List<(string Uri, bool ForceLoad, bool Replace)> Went { get; } = [];

        protected override void NavigateToCore(string uri, NavigationOptions options) =>
            Went.Add((uri, options.ForceLoad, options.ReplaceHistoryEntry));
    }
}
