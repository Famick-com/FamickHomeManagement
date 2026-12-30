using System.Reflection;
using System.Security.Claims;
using Famick.HomeManagement.Core.DTOs.OAuth;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Web.Shared.Authorization;
using Famick.HomeManagement.Web.Shared.Controllers;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace Famick.HomeManagement.Shared.Tests.Unit.Controllers;

/// <summary>What a member is told about an assistant that asks to connect, and how their answer is passed on.</summary>
public class ConnectApiControllerTests
{
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _userId = Guid.NewGuid();
    private readonly Mock<IOAuthConsentService> _consent = new();
    private readonly Mock<ITenantProvider> _tenant = new();
    private readonly ConnectApiController _controller;

    public ConnectApiControllerTests()
    {
        _tenant.SetupGet(t => t.TenantId).Returns(_tenantId);
        _tenant.SetupGet(t => t.UserId).Returns(_userId);
        _consent.Setup(c => c.GetMemberAsync(_tenantId, _userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OAuthMember("Home", MayWrite: true, PlanIncluded: true));
        _controller = new ConnectApiController(_tenant.Object, _consent.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
    }

    private async Task<PendingConnectionDto> ShownAsync(string? name, string redirectUri)
    {
        _consent.Setup(c => c.GetPendingAsync("id", It.IsAny<CancellationToken>())).ReturnsAsync(
            new PendingOAuthSignIn("client", name, redirectUri, WriteRequested: true, ReadOnlyByDefault: false, DateTime.UtcNow));
        var result = await _controller.Pending("id", CancellationToken.None);
        return result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<PendingConnectionDto>().Subject;
    }

    [Theory]
    [InlineData("https://assistant.example/api/callback?x=1", "https://assistant.example", false)]
    [InlineData("https://assistant.example:8443/callback", "https://assistant.example:8443", false)]
    [InlineData("https://known.example@attacker.example/callback", "https://attacker.example", false)]
    [InlineData("https://аssistant.example/callback", "https://xn--ssistant-06g.example", false)]
    [InlineData("http://localhost:3118/callback", "http://localhost:3118", true)]
    [InlineData("http://127.0.0.1:3118/callback", "http://127.0.0.1:3118", true)]
    [InlineData("http://[::1]:3118/callback", "http://[::1]:3118", true)]
    [InlineData("http://app.localhost:3118/callback", "http://app.localhost:3118", true)]
    [InlineData("https://localhost./callback", "https://localhost.", true)]
    [InlineData("http://0.0.0.0:3118/callback", "http://0.0.0.0:3118", true)]
    [InlineData("https://ｌｏｃａｌｈｏｓｔ/callback", "https://localhost", true)]
    [InlineData("https://localhost.example/callback", "https://localhost.example", false)]
    [InlineData("someapp://auth/callback", "someapp://auth", true)]
    [InlineData("com.example.app:/callback", "com.example.app:", true)]
    public async Task The_return_address_shows_who_gets_the_answer(string redirectUri, string shown, bool thisDevice)
    {
        var pending = await ShownAsync("Assistant", redirectUri);

        pending.ReturnsTo.Should().Be(shown);
        pending.ReturnsToThisDevice.Should().Be(thisDevice);
    }

    [Theory]
    [InlineData("Assistant", "Assistant")]
    [InlineData("Line\r\nbreak", "Line break")]
    [InlineData("\uFE0F\u034F", "https://assistant.example")]
    [InlineData("\u3164\u2800", "https://assistant.example")]
    [InlineData("Robot \U0001F916", "Robot \U0001F916")]
    [InlineData("\u202Eevil\u200B", "evil")]
    [InlineData(" \u200B ", "https://assistant.example")]
    [InlineData(null, "https://assistant.example")]
    public async Task A_name_cannot_disguise_the_text_around_it(string? name, string shown)
    {
        (await ShownAsync(name, "https://assistant.example/callback")).ClientName.Should().Be(shown);
    }

    [Fact]
    public async Task A_long_name_is_cut()
    {
        (await ShownAsync(new string('n', 500), "https://assistant.example/callback")).ClientName.Should().HaveLength(81);
        (await ShownAsync(new string('n', 80), "https://assistant.example/callback")).ClientName.Should().HaveLength(80);
    }

    [Fact]
    public async Task A_return_address_that_cannot_be_shown_cannot_be_approved()
    {
        _consent.Setup(c => c.GetPendingAsync("id", It.IsAny<CancellationToken>())).ReturnsAsync(
            new PendingOAuthSignIn("client", "Assistant", "https://\u00AD.example/", true, false, DateTime.UtcNow));

        (await _controller.Pending("id", default)).Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task An_approval_goes_by_the_signed_in_member_and_their_session()
    {
        _controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("iat", "1700000000")], "test"));
        _consent.Setup(c => c.ApproveAsync("id", _tenantId, _userId, true, 1700000000, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OAuthAnswer(OAuthAnswerResult.Answered, "/oauth/authorize?x"));

        var result = await _controller.Approve(new ApproveConnectionRequest { RequestId = "id", AllowWrite = true }, default);

        result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeEquivalentTo(new { ContinueUrl = "/oauth/authorize?x" });
        _controller.Response.Headers.CacheControl.ToString().Should().Be("no-store");
    }

    [Theory]
    [InlineData(OAuthAnswerResult.NotFound, 404)]
    [InlineData(OAuthAnswerResult.NotAllowed, 403)]
    [InlineData(OAuthAnswerResult.PlanNotIncluded, 403)]
    public async Task An_approval_that_does_not_count_says_why(OAuthAnswerResult answer, int status)
    {
        _consent.Setup(c => c.ApproveAsync("id", _tenantId, _userId, false, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OAuthAnswer(answer));

        var result = await _controller.Approve(new ApproveConnectionRequest { RequestId = "id" }, default);

        result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(status);
    }

    [Fact]
    public async Task Everything_is_not_found_while_the_host_runs_no_OAuth_server()
    {
        // Made the way MVC makes it, with nothing registered for the consent service
        await using var services = new ServiceCollection().AddSingleton(_tenant.Object).BuildServiceProvider();
        var controller = ActivatorUtilities.CreateInstance<ConnectApiController>(services);

        (await controller.Pending("id", default)).Should().BeOfType<NotFoundObjectResult>();
        (await controller.Approve(new ApproveConnectionRequest(), default)).Should().BeOfType<NotFoundObjectResult>();
        (await controller.Deny(new DenyConnectionRequest(), default)).Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public void Approving_needs_a_recent_sign_in()
    {
        typeof(ConnectApiController).GetMethod(nameof(ConnectApiController.Approve))!
            .GetCustomAttribute<StepUpAttribute>().Should().NotBeNull();
    }
}
