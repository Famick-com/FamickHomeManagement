using System.Security.Claims;
using Famick.HomeManagement.Core.DTOs.Calendar;
using Famick.HomeManagement.Core.DTOs.Common;
using Famick.HomeManagement.Core.DTOs.Contacts;
using Famick.HomeManagement.Core.DTOs.Home;
using Famick.HomeManagement.Core.DTOs.Stock;
using Famick.HomeManagement.Core.DTOs.Users;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Core.Validators.Calendar;
using Famick.HomeManagement.Domain.Enums;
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
/// A household device reads names, birthdays and groups, the home's upkeep and the pantry, and never
/// how to reach anyone or the household's finances. A member reading the same endpoints sees
/// everything, as before.
/// </summary>
public class HouseholdDeviceViewsTests
{
    private readonly Mock<IContactService> _contacts = new();
    private readonly Mock<IUserManagementService> _users = new();
    private readonly Mock<IHomeService> _home = new();
    private readonly Mock<IStockService> _stock = new();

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
        new Famick.HomeManagement.Core.Validators.Contacts.AddRelationshipRequestValidator(),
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

    private HomeController Home(ClaimsPrincipal user) => new(
        _home.Object,
        Mock.Of<IValidator<HomeSetupRequest>>(),
        Mock.Of<IValidator<UpdateHomeRequest>>(),
        Mock.Of<IValidator<CreateHomeUtilityRequest>>(),
        Mock.Of<IValidator<UpdateHomeUtilityRequest>>(),
        Mock.Of<ITenantProvider>(t => t.TenantId == Guid.NewGuid()),
        NullLogger<HomeController>.Instance) { ControllerContext = As(user) };

    private StockController Stock(ClaimsPrincipal user) => new(
        _stock.Object,
        Mock.Of<ITenantProvider>(t => t.TenantId == Guid.NewGuid()),
        NullLogger<StockController>.Instance) { ControllerContext = As(user) };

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
            SharedWithUsers = [new ContactUserShareDto()]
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
    }

    [Fact]
    public async Task A_device_reading_a_household_gets_its_address_and_phone_but_not_its_members_details()
    {
        var id = Guid.NewGuid();
        _contacts.Setup(c => c.GetByIdAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(new ContactDto
        {
            Id = id, CompanyName = "The Smiths", Notes = "Spare key under the mat", Website = "https://smiths.example",
            Addresses = [new ContactAddressDto()],
            PhoneNumbers = [new ContactPhoneNumberDto()],
            EmailAddresses = [new ContactEmailAddressDto()],
            SocialMedia = [new ContactSocialMediaDto()],
            SharedWithUsers = [new ContactUserShareDto()],
            Members = [Summary()]
        });

        var household = Body<ContactDto>(await Contacts(Device()).Get(id, default));

        household.Addresses.Should().ContainSingle();
        household.PhoneNumbers.Should().ContainSingle();
        household.Website.Should().Be("https://smiths.example");
        household.EmailAddresses.Should().BeEmpty();
        household.SocialMedia.Should().BeEmpty();
        household.SharedWithUsers.Should().BeEmpty();
        household.Notes.Should().BeNull();
        var member = household.Members!.Single();
        member.FirstName.Should().Be("Ann");
        member.PrimaryEmail.Should().BeNull();
        member.PrimaryPhone.Should().BeNull();
        member.PrimaryAddress.Should().BeNull();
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

    // The home, its utilities and stock entries: each field is either kept or blanked for a device.
    // Adding a field to one of these DTOs fails here until someone decides which.

    private static readonly string[] HomeBlanked =
    [
        nameof(HomeDto.InsuranceType), nameof(HomeDto.InsurancePolicyNumber), nameof(HomeDto.InsuranceAgentName),
        nameof(HomeDto.InsuranceAgentPhone), nameof(HomeDto.InsuranceAgentEmail), nameof(HomeDto.MortgageInfo),
        nameof(HomeDto.PropertyTaxAccountNumber), nameof(HomeDto.EscrowDetails), nameof(HomeDto.AppraisalValue),
        nameof(HomeDto.AppraisalDate),
    ];

    private static readonly string[] HomeKept =
    [
        nameof(HomeDto.Id), nameof(HomeDto.Unit), nameof(HomeDto.YearBuilt), nameof(HomeDto.SquareFootage),
        nameof(HomeDto.Bedrooms), nameof(HomeDto.Bathrooms), nameof(HomeDto.HoaName), nameof(HomeDto.HoaContactInfo),
        nameof(HomeDto.HoaRulesLink), nameof(HomeDto.AcFilterSizes), nameof(HomeDto.HeatingType), nameof(HomeDto.AcType),
        nameof(HomeDto.WaterHeaterType), nameof(HomeDto.WaterHeaterSize), nameof(HomeDto.AcFilterReplacementIntervalDays),
        nameof(HomeDto.FridgeWaterFilterType), nameof(HomeDto.UnderSinkFilterType), nameof(HomeDto.WholeHouseFilterType),
        nameof(HomeDto.SmokeCoDetectorBatteryType), nameof(HomeDto.HvacServiceSchedule), nameof(HomeDto.PestControlSchedule),
        nameof(HomeDto.IsSetupComplete), nameof(HomeDto.Utilities), nameof(HomeDto.CreatedAt), nameof(HomeDto.UpdatedAt),
    ];

    private static readonly string[] UtilityBlanked =
        [nameof(HomeUtilityDto.AccountNumber), nameof(HomeUtilityDto.LoginEmail), nameof(HomeUtilityDto.Notes)];

    private static readonly string[] UtilityKept =
    [
        nameof(HomeUtilityDto.Id), nameof(HomeUtilityDto.UtilityType), nameof(HomeUtilityDto.CompanyName),
        nameof(HomeUtilityDto.PhoneNumber), nameof(HomeUtilityDto.Website), nameof(HomeUtilityDto.CreatedAt),
        nameof(HomeUtilityDto.UpdatedAt),
    ];

    private static readonly string[] StockBlanked = [nameof(StockEntryDto.Price), nameof(StockEntryDto.Note)];

    private static readonly string[] StockKept =
    [
        nameof(StockEntryDto.Id), nameof(StockEntryDto.ProductId), nameof(StockEntryDto.ProductName),
        nameof(StockEntryDto.ProductBarcode), nameof(StockEntryDto.Amount), nameof(StockEntryDto.BestBeforeDate),
        nameof(StockEntryDto.PurchasedDate), nameof(StockEntryDto.StockId), nameof(StockEntryDto.Open),
        nameof(StockEntryDto.OpenedDate), nameof(StockEntryDto.OpenTrackingMode), nameof(StockEntryDto.OriginalAmount),
        nameof(StockEntryDto.LocationId), nameof(StockEntryDto.LocationName), nameof(StockEntryDto.ShoppingLocationId),
        nameof(StockEntryDto.ShoppingLocationName), nameof(StockEntryDto.QuantityUnitName), nameof(StockEntryDto.CreatedAt),
        nameof(StockEntryDto.UpdatedAt),
        // When the product counts as due soon (#296): a setting, not a household secret.
        nameof(StockEntryDto.ExpiryWarningDays),
    ];

    private static IEnumerable<string> Fields<T>() =>
        typeof(T).GetProperties().Where(p => p.CanWrite).Select(p => p.Name);

    private static object? Value(object dto, string field) => dto.GetType().GetProperty(field)!.GetValue(dto);

    [Fact]
    public void Every_home_utility_and_stock_field_is_kept_or_blanked_for_devices()
    {
        Fields<HomeDto>().Should().BeEquivalentTo(HomeKept.Concat(HomeBlanked));
        Fields<HomeUtilityDto>().Should().BeEquivalentTo(UtilityKept.Concat(UtilityBlanked));
        Fields<StockEntryDto>().Should().BeEquivalentTo(StockKept.Concat(StockBlanked));
    }

    private static HomeDto FullHome() => new()
    {
        Id = Guid.NewGuid(), YearBuilt = 1998, Bedrooms = 3, AcFilterSizes = "16x25x1", HoaName = "Elm Park HOA",
        InsuranceType = InsuranceType.Homeowners, InsurancePolicyNumber = "HO-123", InsuranceAgentName = "Pat Agent",
        InsuranceAgentPhone = "555-0101", InsuranceAgentEmail = "pat@example.com", MortgageInfo = "First Bank, 30 year",
        PropertyTaxAccountNumber = "PT-9", EscrowDetails = "Monthly", AppraisalValue = 350000m,
        AppraisalDate = new DateTime(2025, 1, 1),
        Utilities =
        [
            new HomeUtilityDto
            {
                UtilityType = UtilityType.Electric, CompanyName = "City Power", PhoneNumber = "555-0102",
                AccountNumber = "ACC-1", LoginEmail = "home@example.com", Notes = "PIN 4321"
            }
        ]
    };

    [Fact]
    public async Task A_device_reading_the_home_gets_its_upkeep_without_its_finances()
    {
        _home.Setup(h => h.GetHomeAsync(It.IsAny<CancellationToken>())).ReturnsAsync(FullHome());

        var home = Body<HomeDto>(await Home(Device()).Get(default));

        home.YearBuilt.Should().Be(1998);
        home.AcFilterSizes.Should().Be("16x25x1");
        home.HoaName.Should().Be("Elm Park HOA");
        HomeBlanked.Should().AllSatisfy(field => Value(home, field).Should().BeNull(field));
        var utility = home.Utilities.Single();
        utility.CompanyName.Should().Be("City Power");
        UtilityBlanked.Should().AllSatisfy(field => Value(utility, field).Should().BeNull(field));
    }

    [Fact]
    public async Task A_member_reading_the_home_sees_everything()
    {
        _home.Setup(h => h.GetHomeAsync(It.IsAny<CancellationToken>())).ReturnsAsync(FullHome());

        var home = Body<HomeDto>(await Home(Member()).Get(default));

        HomeBlanked.Should().AllSatisfy(field => Value(home, field).Should().NotBeNull(field));
        UtilityBlanked.Should().AllSatisfy(field => Value(home.Utilities.Single(), field).Should().NotBeNull(field));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stock_carries_prices_and_notes_for_members_only(bool device)
    {
        _stock.Setup(s => s.ListAsync(It.IsAny<StockFilterRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            new StockEntryDto { ProductName = "Yogurt", BestBeforeDate = DateTime.UtcNow.AddDays(2), Price = 3.49m, Note = "Top shelf" }
        ]);

        var entry = Body<List<StockEntryDto>>(
            await Stock(device ? Device() : Member()).List(new StockFilterRequest { ExpiringWithinDays = 7 }, default)).Single();

        entry.ProductName.Should().Be("Yogurt");
        entry.BestBeforeDate.Should().NotBeNull();
        entry.Price.Should().Be(device ? null : 3.49m);
        entry.Note.Should().Be(device ? null : "Top shelf");
    }
}
