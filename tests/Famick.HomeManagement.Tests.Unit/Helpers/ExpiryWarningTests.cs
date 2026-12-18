using Famick.HomeManagement.Core.Configuration;
using Famick.HomeManagement.Core.Helpers;
using FluentAssertions;

namespace Famick.HomeManagement.Tests.Unit.Helpers;

public class ExpiryWarningTests
{
    private static readonly DateTime Today = new(2026, 12, 17);

    [Fact]
    public void The_notification_default_is_the_shared_default()
    {
        new NotificationSettings().DefaultExpiryWarningDays.Should().Be(ExpiryWarning.DefaultDays);
        ExpiryWarning.DefaultDays.Should().Be(3);
    }

    [Theory]
    [InlineData(null, 3)]
    [InlineData(10, 10)]
    [InlineData(0, 0)]
    public void A_product_setting_wins_over_the_default(int? productDays, int expected)
    {
        ExpiryWarning.DaysFor(productDays, ExpiryWarning.DefaultDays).Should().Be(expected);
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(3, true)]
    [InlineData(4, false)]
    public void Due_soon_runs_from_today_to_the_last_warning_day(int daysAway, bool expected)
    {
        ExpiryWarning.IsDueSoon(Today.AddDays(daysAway), Today, 3).Should().Be(expected);
    }

    [Fact]
    public void The_warning_window_includes_expired_dates_but_due_soon_does_not()
    {
        var yesterday = Today.AddDays(-1);

        ExpiryWarning.IsWithinWarning(yesterday, Today, 3).Should().BeTrue("the summary lists expired items too");
        ExpiryWarning.IsExpired(yesterday, Today).Should().BeTrue();
        ExpiryWarning.IsDueSoon(yesterday, Today, 3).Should().BeFalse();
    }

    [Fact]
    public void Time_of_day_is_ignored()
    {
        ExpiryWarning.IsDueSoon(Today.AddDays(3).AddHours(23), Today.AddHours(1), 3).Should().BeTrue();
        ExpiryWarning.IsExpired(Today.AddHours(1), Today.AddHours(23)).Should().BeFalse();
    }
}
