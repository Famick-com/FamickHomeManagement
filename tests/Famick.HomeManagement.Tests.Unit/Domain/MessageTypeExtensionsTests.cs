using Famick.HomeManagement.Domain.Enums;
using FluentAssertions;

namespace Famick.HomeManagement.Tests.Unit.Domain;

public class MessageTypeExtensionsTests
{
    [Theory]
    [InlineData(MessageType.CalendarReminder)]
    [InlineData(MessageType.Expiry)]
    [InlineData(MessageType.LowStock)]
    [InlineData(MessageType.TaskSummary)]
    [InlineData(MessageType.ChoreDue)]
    public void IsLocallySchedulable_TrueForScheduledTypes(MessageType type)
    {
        type.IsLocallySchedulable().Should().BeTrue();
    }

    [Theory]
    [InlineData(MessageType.NewFeatures)]      // event-driven announcement — stays on push
    [InlineData(MessageType.HouseholdLinked)]  // event-driven, like NewFeatures
    [InlineData(MessageType.HouseholdLinkBroken)]
    [InlineData(MessageType.LinkedHouseholdJoined)]
    [InlineData(MessageType.EmailVerification)] // transactional (100+)
    [InlineData(MessageType.PasswordReset)]
    [InlineData(MessageType.PasswordChanged)]
    [InlineData(MessageType.Welcome)]
    public void IsLocallySchedulable_FalseForEventDrivenAndTransactional(MessageType type)
    {
        type.IsLocallySchedulable().Should().BeFalse();
    }

    [Fact]
    public void ChoreDue_IsOfferedOnlyAsAPhoneAlert()
    {
        MessageType.ChoreDue.IsFeedOnly().Should().BeTrue();
        MessageType.ChoreDue.SupportedChannels().Should().Be(NotificationChannels.Push);
        MessageType.ChoreDue.DefaultEmailEnabled().Should().BeFalse();
    }

    [Fact]
    public void NotificationTypes_SupportEveryChannel_AndTransactionalOnlyEmail()
    {
        MessageType.Expiry.SupportedChannels().Should().Be(
            NotificationChannels.Email | NotificationChannels.Push | NotificationChannels.InApp | NotificationChannels.Sms);
        MessageType.PasswordReset.SupportedChannels().Should().Be(NotificationChannels.Email);
    }

    [Theory]
    [InlineData(MessageType.CalendarReminder, false)]
    [InlineData(MessageType.ChoreDue, false)]
    [InlineData(MessageType.Expiry, true)]
    [InlineData(MessageType.TaskSummary, true)]
    [InlineData(MessageType.LowStock, true)]
    public void DefaultEmailEnabled_IsOffOnlyForPhoneAlerts(MessageType type, bool expected)
    {
        type.DefaultEmailEnabled().Should().Be(expected);
    }

    [Fact]
    public void FeedOnly_ImpliesLocallySchedulable()
    {
        foreach (var type in Enum.GetValues<MessageType>().Where(t => t.IsFeedOnly()))
            type.IsLocallySchedulable().Should().BeTrue($"{type} reaches the phone only through the feed");
    }

    [Fact]
    public void LocallySchedulable_ImpliesNotification_NotTransactional()
    {
        foreach (MessageType type in Enum.GetValues<MessageType>())
        {
            if (type.IsLocallySchedulable())
            {
                type.IsNotification().Should().BeTrue($"{type} is locally schedulable");
                type.IsTransactional().Should().BeFalse($"{type} is locally schedulable");
            }
        }
    }
}
