using System.Security.Claims;
using Famick.HomeManagement.Core.DTOs.Calendar;
using Famick.HomeManagement.Core.DTOs.Common;
using Famick.HomeManagement.Core.DTOs.Contacts;
using Famick.HomeManagement.Core.DTOs.Users;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Core.Validators.Calendar;
using Famick.HomeManagement.FeatureFlags;
using Famick.HomeManagement.Web.Shared.Authentication;
using Famick.HomeManagement.Web.Shared.Controllers.v1;
using FluentAssertions;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Famick.HomeManagement.Shared.Tests.Unit.Controllers;

/// <summary>
/// A household device reads names, birthdays and groups, and never how to reach anyone. A member
/// reading the same endpoints sees everything, as before.
/// </summary>
public class HouseholdDeviceViewsTests
{
    private readonly Mock<IContactService> _contacts = new();
    private readonly Mock<IUserManagementService> _users = new();

    private static ClaimsPrincipal Device() => new(new ClaimsIdentity(
        [new Claim(HouseholdDeviceAuthenticationDefaults.CredentialTypeClaim, HouseholdDeviceAuthenticationDefaults.CredentialType)],
        HouseholdDeviceAuthenticationDefaults.AuthenticationScheme));

    private static ClaimsPrincipal Member() => new(new ClaimsIdentity([new Claim("sub", Guid.NewGuid().ToString())], "Bearer"));

    private static ControllerContext As(ClaimsPrincipal user) => new() { HttpContext = new DefaultHttpContext { User = user } };

    private ContactsController Contacts(ClaimsPrincipal user) => new(
        _contacts.Object,
        Mock.Of<IFileStorageService>(),
        Mock.Of<IFileAccessTokenService>(),
        Mock.Of<IDietaryProfileService>(),
        Mock.Of<IValidator<Famick.HomeManagement.Core.DTOs.MealPlanner.UpdateDietaryProfileRequest>>(),
        Mock.Of<IContactSyncPushService>(),
        Mock.Of<IFeatureFlagService>(),
        Mock.Of<ITenantProvider>(t => t.TenantId == Guid.NewGuid()),
        NullLogger<ContactsController>.Instance) { ControllerContext = As(user) };

    private CalendarController Calendar(ClaimsPrincipal user) => new(
        Mock.Of<ICalendarEventService>(),
        Mock.Of<IExternalCalendarService>(),
        Mock.Of<ICalendarAvailabilityService>(),
        _users.Object,
        Mock.Of<IReminderSyncPushService>(),
        new CalendarEventFilterRequestValidator(),
        new CreateCalendarEventRequestValidator(),
        new UpdateCalendarEventRequestValidator(),
        new FindSlotsRequestValidator(),
        Mock.Of<ITenantProvider>(t => t.TenantId == Guid.NewGuid()),
        NullLogger<CalendarController>.Instance) { ControllerContext = As(user) };

    private static T Body<T>(IActionResult result) => (T)((ObjectResult)result).Value!;

    private static ContactSummaryDto Summary() => new()
    {
        Id = Guid.NewGuid(), FirstName = "Ann", PrimaryEmail = "ann@example.com", PrimaryPhone = "555-0100",
        PrimaryAddress = "1 Main St"
    };

    private void ListReturns(ContactSummaryDto contact) =>
        _contacts.Setup(c => c.ListAsync(It.IsAny<ContactFilterRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedResult<ContactSummaryDto> { Items = [contact], TotalCount = 1, Page = 1, PageSize = 25 });

    [Fact]
    public async Task A_device_listing_contacts_gets_names_without_ways_to_reach_them()
    {
        ListReturns(Summary());

        var listed = Body<PagedResult<ContactSummaryDto>>(await Contacts(Device()).List(new ContactFilterRequest(), default)).Items.Single();

        listed.FirstName.Should().Be("Ann");
        listed.PrimaryEmail.Should().BeNull();
        listed.PrimaryPhone.Should().BeNull();
        listed.PrimaryAddress.Should().BeNull();
    }

    [Fact]
    public async Task A_member_listing_contacts_sees_everything()
    {
        ListReturns(Summary());

        var listed = Body<PagedResult<ContactSummaryDto>>(await Contacts(Member()).List(new ContactFilterRequest(), default)).Items.Single();

        listed.PrimaryEmail.Should().Be("ann@example.com");
    }

    [Fact]
    public async Task A_device_reading_a_contact_gets_the_name_and_birthday_only()
    {
        var id = Guid.NewGuid();
        _contacts.Setup(c => c.GetByIdAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(new ContactDto
        {
            Id = id, FirstName = "Ann", BirthMonth = 4, BirthDay = 12, Notes = "Gate code 1234", Website = "https://ann.example",
            Addresses = [new ContactAddressDto()],
            PhoneNumbers = [new ContactPhoneNumberDto()],
            EmailAddresses = [new ContactEmailAddressDto()],
            SocialMedia = [new ContactSocialMediaDto()],
            SharedWithUsers = [new ContactUserShareDto()],
            Members = [Summary()]
        });

        var contact = Body<ContactDto>(await Contacts(Device()).Get(id, default));

        contact.FirstName.Should().Be("Ann");
        contact.BirthMonth.Should().Be(4);
        contact.Notes.Should().BeNull();
        contact.Website.Should().BeNull();
        contact.Addresses.Should().BeEmpty();
        contact.PhoneNumbers.Should().BeEmpty();
        contact.EmailAddresses.Should().BeEmpty();
        contact.SocialMedia.Should().BeEmpty();
        contact.SharedWithUsers.Should().BeEmpty();
        contact.Members!.Single().PrimaryEmail.Should().BeNull();
    }

    [Fact]
    public async Task A_device_listing_groups_gets_no_addresses()
    {
        _contacts.Setup(c => c.ListGroupsAsync(It.IsAny<ContactFilterRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedResult<ContactGroupSummaryDto>
            {
                Items = [new ContactGroupSummaryDto { GroupName = "Smiths", PrimaryAddress = "1 Main St", Website = "https://smiths.example" }],
                TotalCount = 1, Page = 1, PageSize = 25
            });

        var group = Body<PagedResult<ContactGroupSummaryDto>>(await Contacts(Device()).ListGroups(new ContactFilterRequest(), default)).Items.Single();

        group.GroupName.Should().Be("Smiths");
        group.PrimaryAddress.Should().BeNull();
        group.Website.Should().BeNull();
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, "ann@example.com")]
    public async Task Calendar_members_carry_an_email_for_members_only(bool device, string? email)
    {
        _users.Setup(u => u.GetAllUsersAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
            [new ManagedUserDto { Id = Guid.NewGuid(), FirstName = "Ann", LastName = "Example", Email = "ann@example.com", IsActive = true }]);

        var members = Body<List<CalendarMemberItem>>(await Calendar(device ? Device() : Member()).GetMembers());

        members.Single().DisplayName.Should().Be("Ann Example");
        members.Single().Email.Should().Be(email);
    }
}
