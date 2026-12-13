using Famick.HomeManagement.Core.Configuration;
using Famick.HomeManagement.Core.DTOs.Calendar;
using Famick.HomeManagement.Core.Exceptions;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Infrastructure.Services;
using FluentAssertions;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace Famick.HomeManagement.Shared.Tests.Unit.Calendar;

/// <summary>
/// A subscribed calendar is its owner's: another member of the household can't read, change,
/// sync or delete it, and its reminder setting is set by the owner alone.
/// </summary>
public class ExternalCalendarOwnershipTests : IDisposable
{
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _ownerId = Guid.NewGuid();
    private readonly Guid _otherMemberId = Guid.NewGuid();
    private readonly HomeManagementDbContext _context;
    private readonly ExternalCalendarSubscription _subscription;

    public ExternalCalendarOwnershipTests()
    {
        _context = new HomeManagementDbContext(
            new DbContextOptionsBuilder<HomeManagementDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        _subscription = new ExternalCalendarSubscription
        {
            Id = Guid.NewGuid(), TenantId = _tenantId, UserId = _ownerId, Name = "Work",
            IcsUrl = "https://calendar.example.org/private-token/work.ics", ReminderMinutesBefore = 15
        };
        _context.ExternalCalendarSubscriptions.Add(_subscription);
        _context.SaveChanges();
    }

    public void Dispose() => _context.Dispose();

    [Fact]
    public async Task Another_member_cannot_update_it()
    {
        var update = () => Service().UpdateSubscriptionAsync(_subscription.Id, _otherMemberId, Rename("Mine now"));

        await update.Should().ThrowAsync<EntityNotFoundException>();
        _subscription.Name.Should().Be("Work");
    }

    [Fact]
    public async Task Another_member_cannot_delete_it()
    {
        var delete = () => Service().DeleteSubscriptionAsync(_subscription.Id, _otherMemberId);

        await delete.Should().ThrowAsync<EntityNotFoundException>();
        (await _context.ExternalCalendarSubscriptions.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Another_member_cannot_read_or_sync_it()
    {
        // The link can carry a private token, so it isn't shown to anyone else.
        (await Service().GetSubscriptionAsync(_subscription.Id, _otherMemberId)).Should().BeNull();

        var sync = () => Service().SyncSubscriptionAsync(_subscription.Id, _otherMemberId);
        await sync.Should().ThrowAsync<EntityNotFoundException>();
    }

    [Fact]
    public async Task The_owner_can_update_and_delete_it()
    {
        (await Service().UpdateSubscriptionAsync(_subscription.Id, _ownerId, Rename("Office"))).Name.Should().Be("Office");

        await Service().DeleteSubscriptionAsync(_subscription.Id, _ownerId);

        (await _context.ExternalCalendarSubscriptions.CountAsync()).Should().Be(0);
    }

    // ---- The reminder setting ---------------------------------------------------------------------

    [Fact]
    public async Task An_update_without_the_reminder_field_leaves_reminders_alone()
    {
        // An older client doesn't send it; that mustn't switch the owner's reminders off.
        var dto = await Service().UpdateSubscriptionAsync(_subscription.Id, _ownerId, Rename("Office"));

        dto.ReminderMinutesBefore.Should().Be(15);
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(30, 30)]
    public async Task An_update_sets_or_clears_the_reminder(int sent, int? stored)
    {
        var request = Rename("Work");
        request.ReminderMinutesBefore = sent;

        (await Service().UpdateSubscriptionAsync(_subscription.Id, _ownerId, request))
            .ReminderMinutesBefore.Should().Be(stored);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(10081)]
    public async Task An_update_refuses_a_reminder_out_of_range(int minutes)
    {
        var request = Rename("Work");
        request.ReminderMinutesBefore = minutes;

        var update = () => Service().UpdateSubscriptionAsync(_subscription.Id, _ownerId, request);

        await update.Should().ThrowAsync<ValidationException>();
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(0, null)]
    [InlineData(15, 15)]
    public async Task A_new_subscription_has_reminders_only_when_asked(int? sent, int? stored)
    {
        var dto = await Service().CreateSubscriptionAsync(new CreateExternalCalendarSubscriptionRequest
        {
            Name = "School", IcsUrl = "https://calendar.example.org/school.ics", ReminderMinutesBefore = sent
        }, _ownerId);

        dto.ReminderMinutesBefore.Should().Be(stored);
    }

    private static UpdateExternalCalendarSubscriptionRequest Rename(string name) =>
        new() { Name = name, IsActive = true, SyncIntervalMinutes = 60 };

    private ExternalCalendarService Service()
    {
        var fetcher = new Mock<IOutboundHttpFetcher>();
        fetcher.Setup(f => f.CheckUrl(It.IsAny<Uri>())).Returns((OutboundFetchFailure?)null);
        return new ExternalCalendarService(_context, fetcher.Object, Options.Create(new CalendarSettings()),
            NullLogger<ExternalCalendarService>.Instance);
    }
}
