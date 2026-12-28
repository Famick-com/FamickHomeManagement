using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.Infrastructure.Configuration;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Infrastructure.Services;
using Famick.HomeManagement.Messaging.Interfaces;
using Famick.HomeManagement.Messaging.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Famick.HomeManagement.Shared.Tests.Unit.Services;

/// <summary>
/// Household-link messages are offered as preferences only where households can be linked.
/// </summary>
public class NotificationPreferenceTests : IDisposable
{
    private static readonly MessageType[] HouseholdLinkTypes =
        [MessageType.HouseholdLinked, MessageType.HouseholdLinkBroken, MessageType.LinkedHouseholdJoined];

    private readonly HomeManagementDbContext _context = new(
        new DbContextOptionsBuilder<HomeManagementDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options,
        Mock.Of<ITenantProvider>());

    public void Dispose() => _context.Dispose();

    [Fact]
    public async Task ASingleHouseholdServerLeavesHouseholdLinkMessagesOut()
    {
        var service = new NotificationService(_context, NullLogger<NotificationService>.Instance,
            new MultiTenancyOptions { IsMultiTenantEnabled = false });

        var preferences = await service.GetPreferencesAsync(Guid.NewGuid());

        preferences.Select(p => p.MessageType).Should().NotContain(HouseholdLinkTypes);
        preferences.Select(p => p.MessageType).Should().Contain(MessageType.Expiry);
    }

    [Fact]
    public async Task CalendarRemindersAreNotEmailedUntilSomeoneTurnsThatOn()
    {
        var service = new NotificationService(_context, NullLogger<NotificationService>.Instance);
        var userId = Guid.NewGuid();

        var preferences = await service.GetPreferencesAsync(userId);

        var calendar = preferences.Single(p => p.MessageType == MessageType.CalendarReminder);
        calendar.EmailEnabled.Should().BeFalse();
        calendar.PushEnabled.Should().BeTrue();
        calendar.SupportsEmail.Should().BeTrue();
        preferences.Single(p => p.MessageType == MessageType.Expiry).EmailEnabled.Should().BeTrue();
    }

    [Fact]
    public async Task ASavedCalendarReminderEmailPreferenceIsKept()
    {
        var userId = Guid.NewGuid();
        _context.NotificationPreferences.Add(new NotificationPreference
        {
            UserId = userId,
            MessageType = MessageType.CalendarReminder,
            EmailEnabled = true,
            PushEnabled = true,
            InAppEnabled = true
        });
        await _context.SaveChangesAsync();
        var service = new NotificationService(_context, NullLogger<NotificationService>.Instance);

        var preferences = await service.GetPreferencesAsync(userId);

        preferences.Single(p => p.MessageType == MessageType.CalendarReminder).EmailEnabled.Should().BeTrue();
    }

    [Fact]
    public async Task ChoreDueOffersOnlyThePhoneAlert()
    {
        var service = new NotificationService(_context, NullLogger<NotificationService>.Instance,
            sms: Mock.Of<ISmsService>());

        var preferences = await service.GetPreferencesAsync(Guid.NewGuid());

        var chores = preferences.Single(p => p.MessageType == MessageType.ChoreDue);
        chores.DisplayName.Should().Be("Chores Due");
        chores.PushEnabled.Should().BeTrue();
        chores.SupportsEmail.Should().BeFalse();
        chores.SupportsInApp.Should().BeFalse();
        chores.SupportsSms.Should().BeFalse();
        chores.EmailEnabled.Should().BeFalse();
        chores.InAppEnabled.Should().BeFalse();

        var expiry = preferences.Single(p => p.MessageType == MessageType.Expiry);
        expiry.SupportsEmail.Should().BeTrue();
        expiry.SupportsInApp.Should().BeTrue();
        expiry.SupportsSms.Should().BeTrue();
    }

    [Fact]
    public async Task AServerWithOnlyTheNoOpSmsSenderOffersNoTextMessages()
    {
        var userId = Guid.NewGuid();
        _context.NotificationPreferences.Add(new NotificationPreference
        {
            UserId = userId,
            MessageType = MessageType.Expiry,
            PushEnabled = true,
            SmsEnabled = true
        });
        await _context.SaveChangesAsync();
        var service = new NotificationService(_context, NullLogger<NotificationService>.Instance,
            sms: new NullSmsService(NullLogger<NullSmsService>.Instance));

        var preferences = await service.GetPreferencesAsync(userId);

        preferences.Should().OnlyContain(p => !p.SupportsSms);
        // What was saved is kept, for a server that gets a sender later
        preferences.Single(p => p.MessageType == MessageType.Expiry).SmsEnabled.Should().BeTrue();
    }

    [Fact]
    public async Task AServerThatLinksHouseholdsOffersThem()
    {
        var service = new NotificationService(_context, NullLogger<NotificationService>.Instance,
            new MultiTenancyOptions { IsMultiTenantEnabled = true });

        var preferences = await service.GetPreferencesAsync(Guid.NewGuid());

        preferences.Select(p => p.MessageType).Should().Contain(HouseholdLinkTypes);
        preferences.Single(p => p.MessageType == MessageType.HouseholdLinkBroken).DisplayName
            .Should().Be("Household Unlinked");
    }
}
