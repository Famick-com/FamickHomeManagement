using System.Security.Claims;
using Famick.HomeManagement.Core.DTOs.Mcp;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.FeatureFlags;
using Famick.HomeManagement.Web.Shared.Authorization;
using Famick.HomeManagement.Web.Shared.Controllers.v1;
using Famick.HomeManagement.Web.Shared.OAuth;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Famick.HomeManagement.Shared.Tests.Unit.Controllers;

/// <summary>
/// What a member managing their assistant tokens is told, and what the feature flag switches off.
/// </summary>
public class McpTokensControllerTests
{
    private readonly Mock<IMcpAccessTokenService> _tokens = new();
    private readonly Mock<IFeatureFlagService> _flags = new();
    private readonly Mock<IMcpAccessPolicy> _policy = new();
    private readonly Guid _userId = Guid.NewGuid();
    private readonly Guid _tenantId = Guid.NewGuid();

    public McpTokensControllerTests()
    {
        _flags.Setup(f => f.IsEnabledAsync("mcp_server_enabled", It.IsAny<CancellationToken>())).ReturnsAsync(true);
    }

    [Theory]
    [InlineData(McpTokenCreationResult.Created, 201)]
    [InlineData(McpTokenCreationResult.NameRequired, 400)]
    [InlineData(McpTokenCreationResult.InvalidExpiry, 400)]
    [InlineData(McpTokenCreationResult.NotAllowed, 403)]
    [InlineData(McpTokenCreationResult.PlanNotIncluded, 403)]
    [InlineData(McpTokenCreationResult.WriteNotAllowed, 403)]
    [InlineData(McpTokenCreationResult.TooManyTokens, 409)]
    public async Task Creating_answers_with_the_outcome(McpTokenCreationResult result, int status)
    {
        _tokens.Setup(t => t.CreateAsync(It.IsAny<CreateMcpAccessTokenRequest>(), 1234, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new McpTokenCreation(result, result == McpTokenCreationResult.Created ? new() { Token = "fmcp_x" } : null));

        var controller = Controller("Editor");
        var response = await controller.Create(new() { Name = "Assistant" }, CancellationToken.None);

        response.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(status);
        if (status == 201)
        {
            controller.Response.Headers.CacheControl.ToString().Should().Be("no-store", "the answer holds the token");
        }
    }

    [Fact]
    public async Task With_the_flag_off_none_can_be_created_but_they_can_still_be_revoked()
    {
        _flags.Setup(f => f.IsEnabledAsync("mcp_server_enabled", It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var id = Guid.NewGuid();
        _tokens.Setup(t => t.RevokeAsync(id, false, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        (await Controller("Editor").Create(new() { Name = "Assistant" }, CancellationToken.None)).Should().BeOfType<NotFoundObjectResult>();
        (await Controller("Editor").Revoke(id, CancellationToken.None)).Should().BeOfType<NoContentResult>();
        _tokens.Verify(t => t.CreateAsync(It.IsAny<CreateMcpAccessTokenRequest>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("Viewer", false)]
    [InlineData("Editor", false)]
    [InlineData("Admin", true)]
    public async Task Only_an_admin_revokes_anyone_elses(string role, bool anyMember)
    {
        var id = Guid.NewGuid();

        await Controller(role).Revoke(id, CancellationToken.None);

        _tokens.Verify(t => t.RevokeAsync(id, anyMember, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void Creating_needs_a_recent_sign_in()
    {
        typeof(McpTokensController).GetMethod(nameof(McpTokensController.Create))!
            .IsDefined(typeof(StepUpAttribute), inherit: true).Should().BeTrue();
    }

    [Theory]
    [InlineData(McpAccessStatus.Allowed, true, true, true)]
    [InlineData(McpAccessStatus.Allowed, false, true, false)]
    [InlineData(McpAccessStatus.PlanNotIncluded, false, false, false)]
    public async Task Setup_says_what_the_caller_can_connect(McpAccessStatus status, bool canWrite, bool planIncluded, bool mayAllowWrite)
    {
        _policy.Setup(p => p.CheckAsync(_userId, _tenantId, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new McpAccess(status, canWrite));

        var setup = await SetupAsync(Controller("Editor", OAuthServerAddress.From("https://home.example.com", out _)));

        setup.Should().BeEquivalentTo(new McpSetupDto
        {
            Enabled = true, PlanIncluded = planIncluded, MayAllowWrite = mayAllowWrite, PublicAddress = "https://home.example.com/mcp"
        });
    }

    [Fact]
    public async Task Setup_gives_no_public_address_where_assistants_cannot_sign_in()
    {
        _policy.Setup(p => p.CheckAsync(_userId, _tenantId, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new McpAccess(McpAccessStatus.Allowed, true));

        (await SetupAsync(Controller("Editor"))).PublicAddress.Should().BeNull();
    }

    [Fact]
    public async Task Setup_says_only_that_assistants_are_off_while_the_flag_is()
    {
        _flags.Setup(f => f.IsEnabledAsync("mcp_server_enabled", It.IsAny<CancellationToken>())).ReturnsAsync(false);

        (await SetupAsync(Controller("Editor", OAuthServerAddress.From("https://home.example.com", out _))))
            .Should().BeEquivalentTo(new McpSetupDto());
    }

    [Theory]
    [InlineData("Viewer", false)]
    [InlineData("Editor", false)]
    [InlineData("Admin", true)]
    public async Task Only_an_admin_sees_what_anyone_elses_changed(string role, bool anyMember)
    {
        var id = Guid.NewGuid();
        _tokens.Setup(t => t.ListChangesAsync(id, anyMember, It.IsAny<CancellationToken>())).ReturnsAsync([]);

        (await Controller(role).Changes(id, CancellationToken.None)).Should().BeOfType<OkObjectResult>();
        (await Controller(role).Changes(Guid.NewGuid(), CancellationToken.None)).Should().BeOfType<NotFoundObjectResult>();
        _tokens.Verify(t => t.ListChangesAsync(It.IsAny<Guid>(), !anyMember, It.IsAny<CancellationToken>()), Times.Never);
    }

    private static async Task<McpSetupDto> SetupAsync(McpTokensController controller) =>
        (await controller.Setup(CancellationToken.None)).Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<McpSetupDto>().Subject;

    private McpTokensController Controller(string role, OAuthServerAddress? address = null) =>
        new(_tokens.Object, _flags.Object, _policy.Object,
            Mock.Of<ITenantProvider>(t => t.TenantId == _tenantId && t.UserId == _userId), NullLogger<McpTokensController>.Instance, address)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new("role", role), new("iat", "1234")], "test", "sub", "role"))
                }
            }
        };
}
