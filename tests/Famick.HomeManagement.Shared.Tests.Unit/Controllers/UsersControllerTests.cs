using Famick.HomeManagement.Core.DTOs.Users;
using Famick.HomeManagement.Core.Exceptions;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.Web.Shared.Controllers.v1;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;

namespace Famick.HomeManagement.Shared.Tests.Unit.Controllers;

/// <summary>
/// Unit tests for UsersController focusing on welcome email functionality
/// </summary>
public class UsersControllerTests
{
    private readonly Mock<IUserManagementService> _mockUserManagementService;
    private readonly Mock<ITenantProvider> _mockTenantProvider;
    private readonly Mock<IMemberDataExportService> _memberExports = new();
    private readonly UsersController _controller;
    private readonly Guid _tenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    public UsersControllerTests()
    {
        _mockUserManagementService = new Mock<IUserManagementService>();
        _mockTenantProvider = new Mock<ITenantProvider>();
        _mockTenantProvider.Setup(t => t.TenantId).Returns(_tenantId);

        var logger = new Mock<ILogger<UsersController>>();

        _controller = new UsersController(
            _mockUserManagementService.Object,
            Mock.Of<IHouseholdInvitationService>(),
            _memberExports.Object,
            _mockTenantProvider.Object,
            logger.Object);

        // Set up HttpContext with Request
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Scheme = "https";
        httpContext.Request.Host = new HostString("app.famick.com");
        _controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
    }

    #region Create User Tests

    [Fact]
    public async Task Create_PassesBaseUrlToService()
    {
        // Arrange
        var request = new CreateUserRequest
        {
            Email = "newuser@example.com",
            FirstName = "John",
            LastName = "Doe",
            Roles = new List<Role> { Role.Editor },
            SendWelcomeEmail = true
        };

        var response = new CreateUserResponse
        {
            UserId = Guid.NewGuid(),
            Email = request.Email,
            WelcomeEmailSent = true
        };

        _mockUserManagementService
            .Setup(s => s.CreateUserAsync(
                It.IsAny<CreateUserRequest>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(response);

        // Act
        await _controller.Create(request, CancellationToken.None);

        // Assert - verify service was called with correct baseUrl
        _mockUserManagementService.Verify(
            s => s.CreateUserAsync(
                request,
                "https://app.famick.com",
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task Create_WithSendWelcomeEmailTrue_ReturnsWelcomeEmailSentTrue()
    {
        // Arrange
        var request = new CreateUserRequest
        {
            Email = "newuser@example.com",
            FirstName = "John",
            LastName = "Doe",
            Roles = new List<Role> { Role.Editor },
            SendWelcomeEmail = true
        };

        var response = new CreateUserResponse
        {
            UserId = Guid.NewGuid(),
            Email = request.Email,
            WelcomeEmailSent = true
        };

        _mockUserManagementService
            .Setup(s => s.CreateUserAsync(request, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(response);

        // Act
        var result = await _controller.Create(request, CancellationToken.None);

        // Assert
        var createdResult = result.Should().BeOfType<CreatedAtActionResult>().Subject;
        var returnedResponse = createdResult.Value.Should().BeAssignableTo<CreateUserResponse>().Subject;
        returnedResponse.WelcomeEmailSent.Should().BeTrue();
    }

    [Fact]
    public async Task Create_ThatInvites_Returns202WithNoUserId()
    {
        var request = new CreateUserRequest
        {
            Email = "newuser@example.com",
            FirstName = "John",
            LastName = "Doe",
            Roles = new List<Role> { Role.Editor }
        };
        var response = new CreateUserResponse
        {
            UserId = Guid.Empty,
            Email = request.Email,
            InvitationId = Guid.NewGuid(),
            WelcomeEmailSent = true
        };
        _mockUserManagementService
            .Setup(s => s.CreateUserAsync(request, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(response);

        var result = await _controller.Create(request, CancellationToken.None);

        var accepted = result.Should().BeOfType<AcceptedResult>().Subject;
        accepted.Location.Should().BeNull();
        accepted.Value.Should().BeSameAs(response);
    }

    [Fact]
    public async Task Update_WithoutEmail_Returns200()
    {
        var id = Guid.NewGuid();
        var request = new UpdateUserRequest
        {
            FirstName = "John",
            LastName = "Doe",
            Roles = new List<Role> { Role.Editor },
            IsActive = true
        };
        var user = new ManagedUserDto { Id = id, Email = "john@example.com", FirstName = "John", LastName = "Doe" };
        _mockUserManagementService
            .Setup(s => s.UpdateUserAsync(id, request, It.IsAny<CancellationToken>()))
            .ReturnsAsync(user);

        var result = await _controller.Update(id, request, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeSameAs(user);
    }

    [Fact]
    public async Task Create_WithEmptyEmail_ReturnsBadRequest()
    {
        // Arrange
        var request = new CreateUserRequest
        {
            Email = "",
            FirstName = "John",
            LastName = "Doe",
            Roles = new List<Role> { Role.Editor },
            SendWelcomeEmail = false
        };

        // Act
        var result = await _controller.Create(request, CancellationToken.None);

        // Assert
        result.Should().BeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task Create_WithEmptyFirstName_ReturnsBadRequest()
    {
        // Arrange
        var request = new CreateUserRequest
        {
            Email = "user@example.com",
            FirstName = "",
            LastName = "Doe",
            Roles = new List<Role> { Role.Editor },
            SendWelcomeEmail = false
        };

        // Act
        var result = await _controller.Create(request, CancellationToken.None);

        // Assert
        result.Should().BeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task Create_WithNoRoles_ReturnsBadRequest()
    {
        // Arrange
        var request = new CreateUserRequest
        {
            Email = "user@example.com",
            FirstName = "John",
            LastName = "Doe",
            Roles = new List<Role>(),
            SendWelcomeEmail = false
        };

        // Act
        var result = await _controller.Create(request, CancellationToken.None);

        // Assert
        result.Should().BeOfType<BadRequestObjectResult>();
    }

    [Theory]
    [InlineData(99)]
    [InlineData(-1)]
    public async Task Create_WithAnUnknownRole_ReturnsBadRequest(int role)
    {
        var request = new CreateUserRequest
        {
            Email = "newuser@example.com", FirstName = "John", LastName = "Doe", Roles = [Role.Editor, (Role)role]
        };

        var result = await _controller.Create(request, CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
        _mockUserManagementService.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Create_WithARoleGivenTwice_CreatesItOnce()
    {
        var request = new CreateUserRequest
        {
            Email = "newuser@example.com", FirstName = "John", LastName = "Doe", Roles = [Role.Editor, Role.Editor]
        };
        _mockUserManagementService
            .Setup(s => s.CreateUserAsync(It.IsAny<CreateUserRequest>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CreateUserResponse { UserId = Guid.NewGuid(), Email = request.Email });

        await _controller.Create(request, CancellationToken.None);

        _mockUserManagementService.Verify(s => s.CreateUserAsync(
            It.Is<CreateUserRequest>(r => r.Roles.SequenceEqual(new[] { Role.Editor })),
            It.IsAny<string>(), It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task Update_WithAnUnknownRole_ReturnsBadRequest()
    {
        var request = new UpdateUserRequest { FirstName = "John", LastName = "Doe", Roles = [(Role)99], IsActive = true };

        var result = await _controller.Update(Guid.NewGuid(), request, CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
        _mockUserManagementService.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Update_WithNoLastName_IsSaved()
    {
        // A member given a login from their contact may have no last name.
        var id = Guid.NewGuid();
        var request = new UpdateUserRequest { FirstName = "Cher", LastName = "", Roles = [Role.Viewer], IsActive = true };
        _mockUserManagementService
            .Setup(s => s.UpdateUserAsync(id, request, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ManagedUserDto { Id = id });

        var result = await _controller.Update(id, request, CancellationToken.None);

        result.Should().NotBeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task Update_ThatWouldLeaveNoAdmin_ReturnsBadRequestWithTheReason()
    {
        var id = Guid.NewGuid();
        _mockUserManagementService
            .Setup(s => s.UpdateUserAsync(id, It.IsAny<UpdateUserRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new BusinessRuleViolationException("LastAdmin", "A household needs at least one admin."));

        var result = await _controller.Update(
            id, new UpdateUserRequest { FirstName = "Ann", LastName = "Example", Roles = [Role.Editor] }, CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>()
            .Which.Value.Should().BeEquivalentTo(new { error_message = "A household needs at least one admin." });
    }

    [Fact]
    public async Task Create_HttpSchemeIncludedInBaseUrl()
    {
        // Arrange - Set up HTTP scheme (not HTTPS)
        _controller.ControllerContext.HttpContext.Request.Scheme = "http";
        _controller.ControllerContext.HttpContext.Request.Host = new HostString("localhost:5000");

        var request = new CreateUserRequest
        {
            Email = "newuser@example.com",
            FirstName = "John",
            LastName = "Doe",
            Roles = new List<Role> { Role.Editor },
            SendWelcomeEmail = true
        };

        var response = new CreateUserResponse
        {
            UserId = Guid.NewGuid(),
            Email = request.Email,
            WelcomeEmailSent = true
        };

        _mockUserManagementService
            .Setup(s => s.CreateUserAsync(request, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(response);

        // Act
        await _controller.Create(request, CancellationToken.None);

        // Assert - verify HTTP scheme is used
        _mockUserManagementService.Verify(
            s => s.CreateUserAsync(
                request,
                "http://localhost:5000",
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    #endregion

    #region Remove Member Tests

    // Issue #99. The export runs before the delete because afterwards the member's private
    // contacts are gone; so the order, and stopping when the export fails, is the behaviour.

    private Guid SignIn()
    {
        var adminId = Guid.NewGuid();
        _controller.ControllerContext.HttpContext.User = new System.Security.Claims.ClaimsPrincipal(
            new System.Security.Claims.ClaimsIdentity(
                new[] { new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, adminId.ToString()) },
                "test"));
        return adminId;
    }

    [Fact]
    public async Task Delete_WithExport_SendsTheMemberTheirDataBeforeDeletingThem()
    {
        var adminId = SignIn();
        var memberId = Guid.NewGuid();
        var calls = new List<string>();

        _mockUserManagementService.Setup(s => s.EnsureCanDeleteUserAsync(memberId, adminId, It.IsAny<CancellationToken>()))
            .Callback(() => calls.Add("check")).Returns(Task.CompletedTask);
        _memberExports.Setup(e => e.SendToMemberAsync(memberId, adminId, It.IsAny<CancellationToken>()))
            .Callback(() => calls.Add("export")).Returns(Task.CompletedTask);
        _mockUserManagementService.Setup(s => s.DeleteUserAsync(memberId, adminId, It.IsAny<CancellationToken>()))
            .Callback(() => calls.Add("delete")).Returns(Task.CompletedTask);

        var result = await _controller.Delete(memberId, sendDataExport: true, CancellationToken.None);

        result.Should().BeOfType<NoContentResult>();
        calls.Should().Equal("check", "export", "delete");
    }

    [Fact]
    public async Task Delete_WhenTheExportCannotBeSent_LeavesTheMemberInPlace()
    {
        var adminId = SignIn();
        var memberId = Guid.NewGuid();

        _memberExports.Setup(e => e.SendToMemberAsync(memberId, adminId, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new BusinessRuleViolationException("MemberExportEmailUnavailable", "No mail"));

        var result = await _controller.Delete(memberId, sendDataExport: true, CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
        _mockUserManagementService.Verify(
            s => s.DeleteUserAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Delete_ThatWouldBeRefused_EmailsNothing()
    {
        var adminId = SignIn();
        var memberId = Guid.NewGuid();
        _mockUserManagementService.Setup(s => s.EnsureCanDeleteUserAsync(memberId, adminId, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new BusinessRuleViolationException("LastAdmin", "A household needs at least one admin."));

        var result = await _controller.Delete(memberId, sendDataExport: true, CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>()
            .Which.Value.Should().BeEquivalentTo(new { error_message = "A household needs at least one admin." });
        _memberExports.Verify(
            e => e.SendToMemberAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockUserManagementService.Verify(
            s => s.DeleteUserAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Delete_OfAMemberWhoIsGone_EmailsNothing()
    {
        var adminId = SignIn();
        var memberId = Guid.NewGuid();
        _mockUserManagementService.Setup(s => s.EnsureCanDeleteUserAsync(memberId, adminId, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new EntityNotFoundException("User", memberId));

        var result = await _controller.Delete(memberId, sendDataExport: true, CancellationToken.None);

        result.Should().BeOfType<NotFoundObjectResult>();
        _memberExports.Verify(
            e => e.SendToMemberAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Delete_WithoutExport_DoesNotBuildOne()
    {
        var adminId = SignIn();
        var memberId = Guid.NewGuid();

        await _controller.Delete(memberId, sendDataExport: false, CancellationToken.None);

        _memberExports.Verify(
            e => e.SendToMemberAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockUserManagementService.Verify(s => s.DeleteUserAsync(memberId, adminId, It.IsAny<CancellationToken>()), Times.Once);
        // The delete makes the same checks; the early one only guards the email.
        _mockUserManagementService.Verify(
            s => s.EnsureCanDeleteUserAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    #endregion
}
