using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
using Famick.HomeManagement.Core.DTOs.OAuth;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.FeatureFlags;
using Famick.HomeManagement.Web.Shared.Authorization;
using Famick.HomeManagement.Web.Shared.Controllers;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;

namespace Famick.HomeManagement.Shared.Tests.Unit.Controllers;

/// <summary>What a member is told about an assistant that asks to connect, and how their answer is passed on.</summary>
public class ConnectApiControllerTests
{
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _userId = Guid.NewGuid();
    private readonly Guid _sessionId = Guid.NewGuid();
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
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = SignedIn(("sid", _sessionId.ToString())) } }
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
        _consent.Setup(c => c.ApproveAsync("id", _tenantId, _userId, true, _sessionId, It.IsAny<CancellationToken>()))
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
        _consent.Setup(c => c.ApproveAsync("id", _tenantId, _userId, false, _sessionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OAuthAnswer(answer));

        var result = await _controller.Approve(new ApproveConnectionRequest { RequestId = "id" }, default);

        result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(status);
    }

    [Fact]
    public async Task A_sign_in_without_a_session_cannot_approve()
    {
        _controller.HttpContext.User = SignedIn();

        (await _controller.Approve(new ApproveConnectionRequest { RequestId = "id" }, default))
            .Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(403);

        _consent.Verify(c => c.ApproveAsync(
            It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<bool>(), It.IsAny<Guid>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>Over HTTP, with a sign-in too old for a step-up.</summary>
    [Theory]
    [InlineData(false, "GET", "pending/id", HttpStatusCode.NotFound)]
    [InlineData(false, "POST", "approve", HttpStatusCode.NotFound)]
    [InlineData(false, "POST", "deny", HttpStatusCode.NotFound)]
    [InlineData(true, "POST", "approve", HttpStatusCode.Forbidden)]
    public async Task Everything_is_not_found_while_the_host_runs_no_OAuth_server(
        bool running, string method, string path, HttpStatusCode expected)
    {
        var flags = new Mock<IFeatureFlagService>();
        flags.Setup(f => f.IsEnabledAsync("step_up_enabled", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(flags.Object).AddSingleton(_tenant.Object).AddAuthorization();
        builder.Services.AddControllers(o => o.Filters.Add<StepUpFilter>())
            .AddApplicationPart(typeof(ConnectApiController).Assembly);
        if (running)
        {
            builder.Services.AddSingleton(_consent.Object);
        }
        await using var app = builder.Build();
        app.Use((context, next) =>
        {
            context.User = SignedIn(("sid", _sessionId.ToString()), ("auth_time", "1700000000"));
            return next(context);
        });
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(app.Urls.Single()) };

        var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), $"api/auth/connect/{path}")
        {
            Content = method == "POST" ? JsonContent.Create(new { requestId = "id" }) : null
        });

        response.StatusCode.Should().Be(expected);
        (await response.Content.ReadAsStringAsync()).Contains("STEP_UP_REQUIRED").Should().Be(running);
    }

    [Fact]
    public void Approving_needs_a_recent_sign_in()
    {
        typeof(ConnectApiController).GetMethod(nameof(ConnectApiController.Approve))!
            .GetCustomAttribute<StepUpAttribute>().Should().NotBeNull();
    }

    private static ClaimsPrincipal SignedIn(params (string Type, string Value)[] claims) =>
        new(new ClaimsIdentity(claims.Select(c => new Claim(c.Type, c.Value)), "test"));
}
