using System.Security.Claims;
using Famick.HomeManagement.Core.DTOs.StorageBins;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Web.Shared.Controllers.v1;
using FluentAssertions;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Famick.HomeManagement.Tests.Unit.Controllers;

/// <summary>
/// A bin photo is loaded by an &lt;img&gt; with a token and no sign-in. On a multi-tenant host there
/// is no tenant until the token gives one, so the token is checked first (#308).
/// </summary>
public class StorageBinPhotoDownloadTests
{
    private static readonly Guid Household = Guid.NewGuid();
    private static readonly Guid OtherHousehold = Guid.NewGuid();
    private static readonly Guid PhotoId = Guid.NewGuid();

    private readonly Mock<IStorageBinService> _bins = new();
    private readonly Mock<IFileStorageService> _files = new();
    private readonly Mock<IFileAccessTokenService> _tokens = new();
    private readonly TestTenantProvider _tenant = new();

    public StorageBinPhotoDownloadTests()
    {
        _files.Setup(f => f.GetStorageBinPhotoStreamAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MemoryStream([1, 2, 3]));

        var claims = new FileAccessTokenClaims("storage-bin-photo", PhotoId, Household);
        _tokens.Setup(t => t.TryParseToken("good", out claims)).Returns(true);
        var otherPhoto = new FileAccessTokenClaims("storage-bin-photo", Guid.NewGuid(), Household);
        _tokens.Setup(t => t.TryParseToken("other-photo", out otherPhoto)).Returns(true);
        var otherKind = new FileAccessTokenClaims("product-image", PhotoId, Household);
        _tokens.Setup(t => t.TryParseToken("other-kind", out otherKind)).Returns(true);
    }

    [Fact]
    public async Task A_valid_token_loads_the_photo_without_a_sign_in()
    {
        PhotoIn(Household);

        var result = await Controller(signedInTo: null).DownloadPhoto(PhotoId, "good", CancellationToken.None);

        result.Should().BeOfType<FileStreamResult>();
        _tenant.TenantId.Should().Be(Household, "the token's household is set for the file storage");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-a-token")]
    [InlineData("other-photo")]
    [InlineData("other-kind")]
    public async Task Without_a_valid_token_for_this_photo_it_is_unauthorized(string? token)
    {
        PhotoIn(Household);

        var result = await Controller(signedInTo: null).DownloadPhoto(PhotoId, token, CancellationToken.None);

        result.Should().BeOfType<UnauthorizedResult>();
    }

    [Fact]
    public async Task A_token_for_another_household_does_not_find_the_photo()
    {
        PhotoIn(OtherHousehold);

        var result = await Controller(signedInTo: null).DownloadPhoto(PhotoId, "good", CancellationToken.None);

        result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task A_signed_in_member_gets_their_own_households_photo()
    {
        PhotoIn(Household);

        var result = await Controller(signedInTo: Household).DownloadPhoto(PhotoId, null, CancellationToken.None);

        result.Should().BeOfType<FileStreamResult>();
    }

    [Fact]
    public async Task A_signed_in_member_of_another_household_does_not_find_the_photo()
    {
        PhotoIn(OtherHousehold);

        var result = await Controller(signedInTo: Household).DownloadPhoto(PhotoId, null, CancellationToken.None);

        result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task A_photo_that_no_longer_exists_is_not_found()
    {
        var result = await Controller(signedInTo: null).DownloadPhoto(PhotoId, "good", CancellationToken.None);

        result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task A_photo_whose_file_is_missing_is_not_found()
    {
        PhotoIn(Household);
        _files.Setup(f => f.GetStorageBinPhotoStreamAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Stream?)null);

        var result = await Controller(signedInTo: null).DownloadPhoto(PhotoId, "good", CancellationToken.None);

        result.Should().BeOfType<NotFoundObjectResult>();
    }

    private void PhotoIn(Guid household) =>
        _bins.Setup(b => b.GetPhotoByIdAsync(PhotoId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StorageBinPhotoDto
            {
                Id = PhotoId,
                TenantId = household,
                StorageBinId = Guid.NewGuid(),
                FileName = "bin.jpg",
                ContentType = "image/jpeg",
            });

    private StorageBinsController Controller(Guid? signedInTo)
    {
        if (signedInTo is { } household) _tenant.SetTenantId(household);

        var user = signedInTo is null
            ? new ClaimsPrincipal(new ClaimsIdentity())
            : new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "member")], "Bearer"));

        return new StorageBinsController(
            _bins.Object,
            _files.Object,
            _tokens.Object,
            qrCodeService: null!,
            labelSheetService: null!,
            Mock.Of<IValidator<CreateStorageBinRequest>>(),
            Mock.Of<IValidator<UpdateStorageBinRequest>>(),
            _tenant,
            NullLogger<StorageBinsController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } },
        };
    }

    private sealed class TestTenantProvider : ITenantProvider
    {
        public Guid? TenantId { get; private set; }
        public Guid? UserId { get; private set; }
        public void SetTenantId(Guid tenantId) => TenantId = tenantId;
        public void SetUserId(Guid userId) => UserId = userId;
        public void ClearTenantId() => TenantId = null;
        public void ClearUserId() => UserId = null;
    }
}
