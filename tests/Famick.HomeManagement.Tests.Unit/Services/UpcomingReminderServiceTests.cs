using Famick.HomeManagement.Core.Configuration;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Infrastructure.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Famick.HomeManagement.Tests.Unit.Services;

/// <summary>
/// Unit tests for the offline-reminder prefetch feed. Uses the EF InMemory provider; with no
/// ITenantProvider registered the global tenant filter returns all rows, so correctness relies on
/// the service's own explicit TenantId predicates (which mirror the daily-run evaluators).
/// </summary>
public class UpcomingReminderServiceTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid UserId = Guid.Parse("00000000-0000-0000-0000-0000000000AA");

    private readonly ServiceProvider _serviceProvider;

    public UpcomingReminderServiceTests()
    {
        // The name is generated once, not inside the options lambda. EF invokes that lambda
        // per DbContext instance, so a Guid created inside it gives every scope its own
        // database — setup writes to one, the test reads from another, and every query comes
        // back empty. Which is why the assertions that expected nothing were the ones passing.
        var databaseName = $"upcoming-{Guid.NewGuid()}";

        var services = new ServiceCollection();
        services.AddDbContext<HomeManagementDbContext>(opt =>
            opt.UseInMemoryDatabase(databaseName));
        services.AddLogging();
        _serviceProvider = services.BuildServiceProvider();

        // Every test needs a tenant row so the service can resolve a time zone (falls back to UTC).
        using var scope = _serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<HomeManagementDbContext>();
        db.Tenants.Add(new Tenant { Id = TenantId, Name = "Test Home", TimeZoneId = "UTC" });
        db.Users.Add(new User { Id = UserId, TenantId = TenantId, IsActive = true });
        db.SaveChanges();
    }

    public void Dispose() => _serviceProvider.Dispose();

    private UpcomingReminderService CreateService(
        IServiceScope scope, NotificationSettings? settings = null, TimeProvider? time = null)
    {
        var db = scope.ServiceProvider.GetRequiredService<HomeManagementDbContext>();
        return new UpcomingReminderService(
            db,
            Options.Create(settings ?? new NotificationSettings()),
            scope.ServiceProvider.GetRequiredService<ILogger<UpcomingReminderService>>(),
            time ?? TimeProvider.System);
    }

    private Equipment SeedEquipment(IServiceScope scope, string? usageUnit = "miles")
    {
        var db = scope.ServiceProvider.GetRequiredService<HomeManagementDbContext>();
        var equipment = new Equipment
        {
            Id = Guid.NewGuid(),
            TenantId = TenantId,
            Name = "2023 Acura RDX",
            Kind = EquipmentKind.Vehicle,
            UsageUnit = usageUnit
        };
        db.Equipment.Add(equipment);
        db.SaveChanges();
        return equipment;
    }

    [Fact]
    public async Task GetUpcoming_EquipmentMaintenance_DeepLinksToTheEquipment()
    {
        // Before vehicles folded into equipment this emitted "/vehicles", which was not a route in
        // any client — the reminder arrived pointing at nothing.
        Guid equipmentId;
        var dueDate = DateTime.UtcNow.AddDays(3).Date;
        using (var scope = _serviceProvider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HomeManagementDbContext>();
            var equipment = SeedEquipment(scope);
            equipmentId = equipment.Id;
            db.EquipmentMaintenanceSchedules.Add(new EquipmentMaintenanceSchedule
            {
                Id = Guid.NewGuid(),
                TenantId = TenantId,
                EquipmentId = equipmentId,
                Name = "Oil Change",
                IntervalMonths = 6,
                NextDueDate = dueDate
            });
            db.SaveChanges();
        }

        using var scope2 = _serviceProvider.CreateScope();
        var result = await CreateService(scope2).GetUpcomingAsync(TenantId, UserId, days: 14);

        var maintenance = result.Should().ContainSingle(r => r.Key.StartsWith("eqmaint:")).Subject;
        maintenance.DeepLinkUrl.Should().Be($"/equipment/{equipmentId}");
        maintenance.Title.Should().Contain("Oil Change").And.Contain("2023 Acura RDX");
    }

    [Fact]
    public async Task GetUpcoming_NonVehicleEquipmentMaintenance_AlsoReminds()
    {
        // Equipment produced no maintenance reminders at all before this; only vehicles did.
        using (var scope = _serviceProvider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HomeManagementDbContext>();
            var furnace = new Equipment
            {
                Id = Guid.NewGuid(),
                TenantId = TenantId,
                Name = "Furnace",
                Kind = EquipmentKind.Appliance,
                UsageUnit = "hours"
            };
            db.Equipment.Add(furnace);
            db.EquipmentMaintenanceSchedules.Add(new EquipmentMaintenanceSchedule
            {
                Id = Guid.NewGuid(),
                TenantId = TenantId,
                EquipmentId = furnace.Id,
                Name = "Replace Filter",
                IntervalMonths = 3,
                NextDueDate = DateTime.UtcNow.AddDays(5).Date
            });
            db.SaveChanges();
        }

        using var scope2 = _serviceProvider.CreateScope();
        var result = await CreateService(scope2).GetUpcomingAsync(TenantId, UserId, days: 14);

        result.Should().ContainSingle(r => r.Title.Contains("Replace Filter"));
    }

    [Fact]
    public async Task GetUpcoming_UsageOnlySchedulePastItsThreshold_Reminds()
    {
        // A schedule with only a usage interval has no NextDueDate — CalculateNextDueDate needs a
        // month interval — so every date-keyed query missed it and it never reminded at all.
        Guid equipmentId;
        using (var scope = _serviceProvider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HomeManagementDbContext>();
            var equipment = SeedEquipment(scope);
            equipmentId = equipment.Id;
            db.EquipmentUsageLogs.Add(new EquipmentUsageLog
            {
                Id = Guid.NewGuid(),
                TenantId = TenantId,
                EquipmentId = equipmentId,
                Reading = 50_250,
                Date = DateTime.UtcNow.AddDays(-1)
            });
            db.EquipmentMaintenanceSchedules.Add(new EquipmentMaintenanceSchedule
            {
                Id = Guid.NewGuid(),
                TenantId = TenantId,
                EquipmentId = equipmentId,
                Name = "Tire Rotation",
                IntervalUsage = 5000,
                NextDueUsage = 50_000,
                NextDueDate = null
            });
            db.SaveChanges();
        }

        using var scope2 = _serviceProvider.CreateScope();
        var result = await CreateService(scope2).GetUpcomingAsync(TenantId, UserId, days: 14);

        var usage = result.Should().ContainSingle(r => r.Key.StartsWith("eqmaintusage:")).Subject;
        usage.DeepLinkUrl.Should().Be($"/equipment/{equipmentId}");
        usage.Body.Should().Contain("miles");
    }

    [Fact]
    public async Task GetUpcoming_UsageScheduleBelowItsThreshold_DoesNotRemind()
    {
        using (var scope = _serviceProvider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HomeManagementDbContext>();
            var equipment = SeedEquipment(scope);
            db.EquipmentUsageLogs.Add(new EquipmentUsageLog
            {
                Id = Guid.NewGuid(),
                TenantId = TenantId,
                EquipmentId = equipment.Id,
                Reading = 48_000,
                Date = DateTime.UtcNow.AddDays(-1)
            });
            db.EquipmentMaintenanceSchedules.Add(new EquipmentMaintenanceSchedule
            {
                Id = Guid.NewGuid(),
                TenantId = TenantId,
                EquipmentId = equipment.Id,
                Name = "Tire Rotation",
                IntervalUsage = 5000,
                NextDueUsage = 50_000
            });
            db.SaveChanges();
        }

        using var scope2 = _serviceProvider.CreateScope();
        var result = await CreateService(scope2).GetUpcomingAsync(TenantId, UserId, days: 14);

        result.Should().NotContain(r => r.Key.StartsWith("eqmaintusage:"));
    }

    [Fact]
    public async Task GetUpcoming_WhenNoData_ReturnsEmpty()
    {
        using var scope = _serviceProvider.CreateScope();
        var service = CreateService(scope);

        var result = await service.GetUpcomingAsync(TenantId, UserId, days: 14);

        result.Should().BeEmpty();
    }

    [Fact]
    public async Task GetUpcoming_CalendarEvent_FiresReminderMinutesBeforeStart()
    {
        var eventId = Guid.NewGuid();
        var startUtc = DateTime.UtcNow.AddDays(2).Date.AddHours(15); // fixed future time
        using (var scope = _serviceProvider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HomeManagementDbContext>();
            db.CalendarEvents.Add(new CalendarEvent
            {
                Id = eventId,
                TenantId = TenantId,
                Title = "Dentist",
                StartTimeUtc = startUtc,
                EndTimeUtc = startUtc.AddHours(1),
                ReminderMinutesBefore = 60,
                CreatedByUserId = UserId,
                Members = new List<CalendarEventMember>
                {
                    new() { Id = Guid.NewGuid(), CalendarEventId = eventId, UserId = UserId, ParticipationType = ParticipationType.Involved }
                }
            });
            db.SaveChanges();
        }

        using var scope2 = _serviceProvider.CreateScope();
        var result = await CreateService(scope2).GetUpcomingAsync(TenantId, UserId, days: 14);

        result.Should().ContainSingle();
        var reminder = result[0];
        reminder.Type.Should().Be(MessageType.CalendarReminder);
        reminder.FireAtUtc.Should().Be(startUtc.AddMinutes(-60));
        reminder.DeepLinkUrl.Should().Be($"/calendar/events/{eventId}");
        reminder.Key.Should().StartWith($"cal:{eventId}:");
        reminder.TimeSensitive.Should().BeTrue();
    }

    [Fact]
    public async Task GetUpcoming_AllDayEventReminder_IsNotTimeSensitive()
    {
        // It has no start time to be late for, so it shouldn't break through Focus.
        var eventId = Guid.NewGuid();
        var startUtc = DateTime.UtcNow.AddDays(3).Date;
        using (var scope = _serviceProvider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HomeManagementDbContext>();
            db.CalendarEvents.Add(new CalendarEvent
            {
                Id = eventId,
                TenantId = TenantId,
                Title = "Birthday",
                IsAllDay = true,
                StartTimeUtc = startUtc,
                EndTimeUtc = startUtc.AddDays(1),
                ReminderMinutesBefore = 1440,
                CreatedByUserId = UserId,
                Members = new List<CalendarEventMember>
                {
                    new() { Id = Guid.NewGuid(), CalendarEventId = eventId, UserId = UserId, ParticipationType = ParticipationType.Involved }
                }
            });
            db.SaveChanges();
        }

        using var scope2 = _serviceProvider.CreateScope();
        var result = await CreateService(scope2).GetUpcomingAsync(TenantId, UserId, days: 14);

        result.Should().ContainSingle(r => r.Type == MessageType.CalendarReminder)
            .Which.TimeSensitive.Should().BeFalse();
    }

    [Fact]
    public async Task GetUpcoming_TheTimeSensitiveFlagChangesTheHash_AndOnlyWhereItIsSet()
    {
        // Phones reschedule a reminder when its hash changes, which is how ones scheduled before
        // the flag existed pick it up. Reminders without it keep their old hash and stay put.
        var eventId = Guid.NewGuid();
        var startUtc = DateTime.UtcNow.AddDays(2).Date.AddHours(15);
        using (var scope = _serviceProvider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HomeManagementDbContext>();
            db.CalendarEvents.Add(new CalendarEvent
            {
                Id = eventId,
                TenantId = TenantId,
                Title = "Dentist",
                StartTimeUtc = startUtc,
                EndTimeUtc = startUtc.AddHours(1),
                ReminderMinutesBefore = 60,
                CreatedByUserId = UserId,
                Members = new List<CalendarEventMember>
                {
                    new() { Id = Guid.NewGuid(), CalendarEventId = eventId, UserId = UserId, ParticipationType = ParticipationType.Involved }
                }
            });
            db.TodoItems.Add(new TodoItem
            {
                Id = Guid.NewGuid(),
                TenantId = TenantId,
                Reason = "Take out trash",
                DateEntered = DateTime.UtcNow
            });
            db.SaveChanges();
        }

        using var scope2 = _serviceProvider.CreateScope();
        var result = await CreateService(scope2).GetUpcomingAsync(TenantId, UserId, days: 14);

        var calendar = result.Single(r => r.Type == MessageType.CalendarReminder);
        calendar.ContentHash.Should().NotBe(HashWithoutTheFlag(calendar));
        var digest = result.Single(r => r.Type == MessageType.TaskSummary);
        digest.ContentHash.Should().Be(HashWithoutTheFlag(digest));
    }

    /// <summary>The content hash as it was computed before reminders had a time-sensitive flag.</summary>
    private static string HashWithoutTheFlag(Core.DTOs.Notifications.UpcomingReminderDto r) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            $"{(int)r.Type}|{r.FireAtUtc:o}|{r.Title}|{r.Body}|{r.DeepLinkUrl}")));

    [Fact]
    public async Task GetUpcoming_CalendarEvent_SkippedWhenUserNotInvolved()
    {
        var eventId = Guid.NewGuid();
        var startUtc = DateTime.UtcNow.AddDays(2).Date.AddHours(15);
        using (var scope = _serviceProvider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HomeManagementDbContext>();
            db.CalendarEvents.Add(new CalendarEvent
            {
                Id = eventId,
                TenantId = TenantId,
                Title = "Not mine",
                StartTimeUtc = startUtc,
                EndTimeUtc = startUtc.AddHours(1),
                ReminderMinutesBefore = 30,
                CreatedByUserId = UserId,
                Members = new List<CalendarEventMember>
                {
                    new() { Id = Guid.NewGuid(), CalendarEventId = eventId, UserId = Guid.NewGuid(), ParticipationType = ParticipationType.Involved }
                }
            });
            db.SaveChanges();
        }

        using var scope2 = _serviceProvider.CreateScope();
        var result = await CreateService(scope2).GetUpcomingAsync(TenantId, UserId, days: 14);

        result.Should().BeEmpty();
    }

    [Fact]
    public async Task GetUpcoming_ExpiringStock_ProducesSingleExpiryDigest()
    {
        using (var scope = _serviceProvider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HomeManagementDbContext>();
            // Two items within the default 3-day warning window -> one aggregate digest.
            foreach (var (name, days) in new[] { ("Milk", 2), ("Eggs", 1) })
            {
                var productId = Guid.NewGuid();
                var product = new Product { Id = productId, TenantId = TenantId, Name = name, IsActive = true };
                db.Products.Add(product);
                db.Stock.Add(new StockEntry
                {
                    Id = Guid.NewGuid(),
                    TenantId = TenantId,
                    ProductId = productId,
                    Product = product,
                    Amount = 1m,
                    StockId = $"s-{name}",
                    BestBeforeDate = DateTime.UtcNow.Date.AddDays(days)
                });
            }
            db.SaveChanges();
        }

        using var scope2 = _serviceProvider.CreateScope();
        var result = await CreateService(scope2).GetUpcomingAsync(TenantId, UserId, days: 14);

        result.Should().ContainSingle(r => r.Type == MessageType.Expiry);
        var expiry = result.First(r => r.Type == MessageType.Expiry);
        expiry.FireAtUtc.Should().BeAfter(DateTime.UtcNow);
        expiry.Title.Should().Contain("2 item(s) expiring soon");
        expiry.DeepLinkUrl.Should().Be("/stock");
        expiry.Key.Should().StartWith("exp:");
    }

    [Fact]
    public async Task GetUpcoming_ExpiryDigest_UsesTheHouseholdsDateWhenItFires()
    {
        // 20:59 UTC on the 14th is 07:59 on the 15th in Sydney, so the digest fires at 08:00 on
        // the 15th. A best-before of the 22nd is inside a 7-day window from the 15th, as the
        // summary email sees it a minute later, but not from the UTC date of the 14th.
        using (var scope = _serviceProvider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HomeManagementDbContext>();
            db.Tenants.Single(t => t.Id == TenantId).TimeZoneId = "Australia/Sydney";
            var productId = Guid.NewGuid();
            var product = new Product { Id = productId, TenantId = TenantId, Name = "Cheese", IsActive = true, ExpiryWarningDays = 7 };
            db.Products.Add(product);
            db.Stock.Add(new StockEntry
            {
                Id = Guid.NewGuid(), TenantId = TenantId, ProductId = productId, Product = product,
                Amount = 1m, StockId = "s-cheese", BestBeforeDate = new DateTime(2026, 12, 22)
            });
            db.SaveChanges();
        }

        using var scope2 = _serviceProvider.CreateScope();
        var result = await CreateService(scope2, time: new ManualClock(DateTimeOffset.Parse("2026-12-14T20:59:00Z")))
            .GetUpcomingAsync(TenantId, UserId, days: 14);

        var expiry = result.Should().ContainSingle(r => r.Type == MessageType.Expiry).Subject;
        expiry.FireAtUtc.Should().Be(new DateTime(2026, 12, 14, 21, 0, 0, DateTimeKind.Utc));
        expiry.Key.Should().Be("exp:2026-12-15");
    }

    // ---- Subscribed calendars ---------------------------------------------------------------

    private static readonly DateTimeOffset SubscriptionNow = DateTimeOffset.Parse("2026-12-14T15:00:00Z");

    private Guid SeedSubscription(IServiceScope scope, Guid ownerId, int? reminderMinutes,
        params (string Title, DateTime StartUtc, bool IsAllDay)[] events)
    {
        var db = scope.ServiceProvider.GetRequiredService<HomeManagementDbContext>();
        var subscriptionId = Guid.NewGuid();
        db.ExternalCalendarSubscriptions.Add(new ExternalCalendarSubscription
        {
            Id = subscriptionId, TenantId = TenantId, UserId = ownerId, Name = "Work",
            IcsUrl = "https://calendar.example.org/work.ics", ReminderMinutesBefore = reminderMinutes
        });
        foreach (var (title, startUtc, isAllDay) in events)
        {
            db.ExternalCalendarEvents.Add(new ExternalCalendarEvent
            {
                Id = Guid.NewGuid(), SubscriptionId = subscriptionId, ExternalUid = $"{title}@example.org",
                Title = title, StartTimeUtc = startUtc, EndTimeUtc = startUtc.AddHours(1), IsAllDay = isAllDay
            });
        }
        db.SaveChanges();
        return subscriptionId;
    }

    [Fact]
    public async Task GetUpcoming_SubscribedCalendar_RemindsItsOwnerOfTimedEvents()
    {
        var start = new DateTime(2026, 12, 16, 15, 0, 0, DateTimeKind.Utc);
        Guid subscriptionId;
        using (var scope = _serviceProvider.CreateScope())
            subscriptionId = SeedSubscription(scope, UserId, 15,
                ("Design review", start, false), ("Company holiday", start.Date.AddDays(1), true));

        using var scope2 = _serviceProvider.CreateScope();
        var result = await CreateService(scope2, time: new ManualClock(SubscriptionNow))
            .GetUpcomingAsync(TenantId, UserId, days: 14);

        var reminder = result.Should().ContainSingle(r => r.Type == MessageType.CalendarReminder,
            "the all-day event has no time to be reminded of").Subject;
        reminder.Title.Should().Be("Upcoming: Design review");
        reminder.FireAtUtc.Should().Be(start.AddMinutes(-15));
        reminder.TimeSensitive.Should().BeTrue();
        reminder.Key.Should().StartWith($"ext:{subscriptionId}:").And.EndWith(start.ToString("o"));
    }

    [Fact]
    public async Task GetUpcoming_SubscribedCalendar_NothingForOtherMembersOrWithRemindersOff()
    {
        var start = new DateTime(2026, 12, 16, 15, 0, 0, DateTimeKind.Utc);
        using (var scope = _serviceProvider.CreateScope())
        {
            SeedSubscription(scope, Guid.NewGuid(), 15, ("Someone else's meeting", start, false));
            SeedSubscription(scope, UserId, null, ("Meeting with reminders off", start, false));
        }

        using var scope2 = _serviceProvider.CreateScope();
        var result = await CreateService(scope2, time: new ManualClock(SubscriptionNow))
            .GetUpcomingAsync(TenantId, UserId, days: 14);

        result.Should().NotContain(r => r.Type == MessageType.CalendarReminder);
    }

    [Fact]
    public async Task GetUpcoming_RespectsPushDisabledPreference()
    {
        var productId = Guid.NewGuid();
        using (var scope = _serviceProvider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HomeManagementDbContext>();
            var product = new Product { Id = productId, TenantId = TenantId, Name = "Eggs", IsActive = true };
            db.Products.Add(product);
            db.Stock.Add(new StockEntry
            {
                Id = Guid.NewGuid(),
                TenantId = TenantId,
                ProductId = productId,
                Product = product,
                Amount = 1m,
                StockId = "s2",
                BestBeforeDate = DateTime.UtcNow.Date.AddDays(2) // within default 3-day window
            });
            db.NotificationPreferences.Add(new NotificationPreference
            {
                Id = Guid.NewGuid(),
                TenantId = TenantId,
                UserId = UserId,
                MessageType = MessageType.Expiry,
                PushEnabled = false
            });
            db.SaveChanges();
        }

        using var scope2 = _serviceProvider.CreateScope();
        var result = await CreateService(scope2).GetUpcomingAsync(TenantId, UserId, days: 14);

        result.Should().NotContain(r => r.Type == MessageType.Expiry);
    }

    [Fact]
    public async Task GetUpcoming_IncompleteTodo_ProducesTaskDigest()
    {
        using (var scope = _serviceProvider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HomeManagementDbContext>();
            db.TodoItems.Add(new TodoItem
            {
                Id = Guid.NewGuid(),
                TenantId = TenantId,
                Reason = "Take out trash",
                DateEntered = DateTime.UtcNow,
                IsCompleted = false
            });
            db.SaveChanges();
        }

        using var scope2 = _serviceProvider.CreateScope();
        var result = await CreateService(scope2).GetUpcomingAsync(TenantId, UserId, days: 14);

        result.Should().Contain(r => r.Type == MessageType.TaskSummary && r.Key.StartsWith("task:"));
    }

    private Guid SeedChore(string periodType, int? periodDays = null, params DateTime[] completions) =>
        SeedChore(periodType, periodDays, dueTime: null, assignedTo: null, completions);

    private Guid SeedChore(
        string periodType, int? periodDays, TimeOnly? dueTime, Guid? assignedTo, params DateTime[] completions)
    {
        using var scope = _serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<HomeManagementDbContext>();
        var chore = new Chore
        {
            Id = Guid.NewGuid(),
            TenantId = TenantId,
            Name = "Water plants",
            PeriodType = periodType,
            PeriodDays = periodDays,
            DueTime = dueTime,
            NextExecutionAssignedToUserId = assignedTo
        };
        db.Chores.Add(chore);
        foreach (var done in completions)
        {
            db.ChoresLog.Add(new ChoreLog
            {
                Id = Guid.NewGuid(),
                TenantId = TenantId,
                ChoreId = chore.Id,
                TrackedTime = done
            });
        }
        db.SaveChanges();
        return chore.Id;
    }

    [Fact]
    public async Task GetUpcoming_WeeklyChore_RemindsOnItsWeekday()
    {
        // PeriodDays is the weekday here, not an interval. The feed used to add it to the last
        // completion, and treated a chore that had never been done as overdue.
        var dueDate = DateTime.UtcNow.Date.AddDays(2);
        var choreId = SeedChore("weekly", (int)dueDate.DayOfWeek);

        using var scope = _serviceProvider.CreateScope();
        var result = await CreateService(scope).GetUpcomingAsync(TenantId, UserId, days: 14);

        var reminder = result.Should().ContainSingle(r => r.Key.StartsWith("chore:")).Subject;
        reminder.Key.Should().Be($"chore:{choreId}:{dueDate:yyyy-MM-dd}");
        reminder.FireAtUtc.Should().Be(dueDate.AddHours(8));
        reminder.Type.Should().Be(MessageType.ChoreDue);
        reminder.TimeSensitive.Should().BeFalse();
    }

    [Fact]
    public async Task GetUpcoming_ChoreWithADueTime_FiresThenAndIsTimeSensitive()
    {
        var dueDate = DateTime.UtcNow.Date.AddDays(2);
        var choreId = SeedChore("weekly", (int)dueDate.DayOfWeek, new TimeOnly(18, 30), assignedTo: null);

        using var scope = _serviceProvider.CreateScope();
        var result = await CreateService(scope).GetUpcomingAsync(TenantId, UserId, days: 14);

        var reminder = result.Should().ContainSingle(r => r.Key.StartsWith("chore:")).Subject;
        reminder.Key.Should().Be($"chore:{choreId}:{dueDate:yyyy-MM-dd}");
        reminder.Type.Should().Be(MessageType.ChoreDue);
        reminder.FireAtUtc.Should().Be(dueDate.AddHours(18).AddMinutes(30));
        reminder.TimeSensitive.Should().BeTrue();
        reminder.Body.Should().StartWith("Due at ");
    }

    [Fact]
    public async Task GetUpcoming_ManualChoreWithADueTime_IsRemindedThen()
    {
        // A manual chore has no schedule, but given a time it's a one-off, due at that time.
        var dueAt = DateTime.UtcNow.Date.AddDays(2).AddHours(11).AddMinutes(32);
        var choreId = SeedChore("manually", null, new TimeOnly(11, 32), assignedTo: null);
        SetStartDate(choreId, dueAt);

        using var scope = _serviceProvider.CreateScope();
        var result = await CreateService(scope).GetUpcomingAsync(TenantId, UserId, days: 14);

        var reminder = result.Should().ContainSingle(r => r.Key.StartsWith("chore:")).Subject;
        reminder.Key.Should().Be($"chore:{choreId}:{dueAt:yyyy-MM-dd}");
        reminder.FireAtUtc.Should().Be(dueAt);
        reminder.TimeSensitive.Should().BeTrue();
    }

    [Fact]
    public async Task GetUpcoming_ManualChoreWithOnlyAStartDate_IsNotReminded()
    {
        var choreId = SeedChore("manually");
        SetStartDate(choreId, DateTime.UtcNow.Date.AddDays(2));

        using var scope = _serviceProvider.CreateScope();
        var result = await CreateService(scope).GetUpcomingAsync(TenantId, UserId, days: 14);

        result.Should().NotContain(r => r.Key.StartsWith("chore:"));
    }

    private void SetStartDate(Guid choreId, DateTime startUtc)
    {
        using var scope = _serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<HomeManagementDbContext>();
        db.Chores.Single(c => c.Id == choreId).StartDate = startUtc;
        db.SaveChanges();
    }

    [Fact]
    public async Task GetUpcoming_ChoreAssignedToSomeoneElse_IsNotRemindedToThisMember()
    {
        var dueDate = DateTime.UtcNow.Date.AddDays(2);
        SeedChore("weekly", (int)dueDate.DayOfWeek, dueTime: null, assignedTo: Guid.NewGuid());

        using var scope = _serviceProvider.CreateScope();
        var result = await CreateService(scope).GetUpcomingAsync(TenantId, UserId, days: 14);

        result.Should().NotContain(r => r.Key.StartsWith("chore:"));
    }

    [Fact]
    public async Task GetUpcoming_ChoreAssignedToThisMember_IsReminded()
    {
        var dueDate = DateTime.UtcNow.Date.AddDays(2);
        SeedChore("weekly", (int)dueDate.DayOfWeek, dueTime: null, assignedTo: UserId);

        using var scope = _serviceProvider.CreateScope();
        var result = await CreateService(scope).GetUpcomingAsync(TenantId, UserId, days: 14);

        result.Should().ContainSingle(r => r.Key.StartsWith("chore:"));
    }

    private Guid SeedUser(bool active = true)
    {
        using var scope = _serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<HomeManagementDbContext>();
        var id = Guid.NewGuid();
        db.Users.Add(new User { Id = id, TenantId = TenantId, IsActive = active });
        db.SaveChanges();
        return id;
    }

    private void ShareChore(Guid choreId, string config)
    {
        using var scope = _serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<HomeManagementDbContext>();
        var chore = db.Chores.Single(c => c.Id == choreId);
        chore.AssignmentType = "shared";
        chore.AssignmentConfig = config;
        db.SaveChanges();
    }

    [Fact]
    public async Task GetUpcoming_SharedChore_IsRemindedToEachOfItsMembers()
    {
        var other = SeedUser();
        var dueDate = DateTime.UtcNow.Date.AddDays(2);
        var choreId = SeedChore("weekly", (int)dueDate.DayOfWeek);
        ShareChore(choreId, System.Text.Json.JsonSerializer.Serialize(new[] { other, UserId }));

        foreach (var member in new[] { UserId, other })
        {
            using var scope = _serviceProvider.CreateScope();
            var result = await CreateService(scope).GetUpcomingAsync(TenantId, member, days: 14);

            result.Should().ContainSingle(r => r.Key == $"chore:{choreId}:{dueDate:yyyy-MM-dd}");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetUpcoming_SharedChore_IsNotRemindedToSomeoneOutsideIt(bool commaSeparated)
    {
        var first = SeedUser();
        var second = SeedUser();
        var dueDate = DateTime.UtcNow.Date.AddDays(2);
        var choreId = SeedChore("weekly", (int)dueDate.DayOfWeek);
        ShareChore(choreId, commaSeparated
            ? $"{first},{second}"
            : System.Text.Json.JsonSerializer.Serialize(new[] { first, second }));

        using var scope = _serviceProvider.CreateScope();
        var result = await CreateService(scope).GetUpcomingAsync(TenantId, UserId, days: 14);

        result.Should().NotContain(r => r.Key.StartsWith("chore:"));
    }

    [Fact]
    public async Task GetUpcoming_SharedChore_IsRemindedOnlyToItsMembersStillActive()
    {
        var deactivated = SeedUser(active: false);
        var outsider = SeedUser();
        var dueDate = DateTime.UtcNow.Date.AddDays(2);
        var choreId = SeedChore("weekly", (int)dueDate.DayOfWeek);
        ShareChore(choreId, System.Text.Json.JsonSerializer.Serialize(new[] { deactivated, UserId }));

        using var scope = _serviceProvider.CreateScope();
        var service = CreateService(scope);

        (await service.GetUpcomingAsync(TenantId, UserId, days: 14)).Should().ContainSingle(r => r.Key.StartsWith("chore:"));
        (await service.GetUpcomingAsync(TenantId, outsider, days: 14)).Should().NotContain(r => r.Key.StartsWith("chore:"));
    }

    [Fact]
    public async Task GetUpcoming_SharedChoreWhoseMembersAreAllGone_IsRemindedToEveryone()
    {
        // One member deactivated, one deleted (never a user here): the chore would otherwise
        // remind nobody.
        var deactivated = SeedUser(active: false);
        var dueDate = DateTime.UtcNow.Date.AddDays(2);
        var choreId = SeedChore("weekly", (int)dueDate.DayOfWeek);
        ShareChore(choreId, System.Text.Json.JsonSerializer.Serialize(new[] { deactivated, Guid.NewGuid() }));

        using var scope = _serviceProvider.CreateScope();
        var result = await CreateService(scope).GetUpcomingAsync(TenantId, UserId, days: 14);

        result.Should().ContainSingle(r => r.Key == $"chore:{choreId}:{dueDate:yyyy-MM-dd}");
    }

    [Fact]
    public async Task GetUpcoming_SharedChoreWithNoMembersListed_IsRemindedToEveryone()
    {
        var dueDate = DateTime.UtcNow.Date.AddDays(2);
        var choreId = SeedChore("weekly", (int)dueDate.DayOfWeek);
        ShareChore(choreId, "[]");

        using var scope = _serviceProvider.CreateScope();
        var result = await CreateService(scope).GetUpcomingAsync(TenantId, UserId, days: 14);

        result.Should().ContainSingle(r => r.Key.StartsWith("chore:"));
    }

    [Fact]
    public async Task GetUpcoming_ChoreRemindersFollowTheChoreDuePreference_NotTheTaskOne()
    {
        var dueDate = DateTime.UtcNow.Date.AddDays(2);
        SeedChore("weekly", (int)dueDate.DayOfWeek);
        SeedChore("daily", null, DateTime.UtcNow.AddDays(-3)); // overdue, for the digest
        SetPushDisabled(MessageType.ChoreDue);

        using (var scope = _serviceProvider.CreateScope())
        {
            var result = await CreateService(scope).GetUpcomingAsync(TenantId, UserId, days: 14);

            result.Should().NotContain(r => r.Type == MessageType.ChoreDue);
            result.Should().ContainSingle(r => r.Key.StartsWith("task:"))
                .Which.Body.Should().Contain("1 overdue chore(s)");
        }

        SetPushDisabled(MessageType.TaskSummary);
        SetPushEnabled(MessageType.ChoreDue);

        using (var scope = _serviceProvider.CreateScope())
        {
            var result = await CreateService(scope).GetUpcomingAsync(TenantId, UserId, days: 14);

            result.Should().NotContain(r => r.Type == MessageType.TaskSummary);
            result.Should().ContainSingle(r => r.Type == MessageType.ChoreDue);
        }
    }

    private void SetPushDisabled(MessageType type) => SetPush(type, enabled: false);

    private void SetPushEnabled(MessageType type) => SetPush(type, enabled: true);

    private void SetPush(MessageType type, bool enabled)
    {
        using var scope = _serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<HomeManagementDbContext>();
        var pref = db.NotificationPreferences.SingleOrDefault(p => p.UserId == UserId && p.MessageType == type);
        if (pref is null)
        {
            pref = new NotificationPreference { Id = Guid.NewGuid(), TenantId = TenantId, UserId = UserId, MessageType = type };
            db.NotificationPreferences.Add(pref);
        }
        pref.PushEnabled = enabled;
        db.SaveChanges();
    }

    [Fact]
    public async Task GetUpcoming_DailyChore_RemindsTheNextDay()
    {
        // Daily chores have no PeriodDays, and the feed used to skip every chore without one.
        var now = DateTime.UtcNow;
        var choreId = SeedChore("daily", null, now);

        using var scope = _serviceProvider.CreateScope();
        var result = await CreateService(scope).GetUpcomingAsync(TenantId, UserId, days: 14);

        result.Should().Contain(r => r.Key == $"chore:{choreId}:{now.Date.AddDays(1):yyyy-MM-dd}");
    }

    [Fact]
    public async Task GetUpcoming_OverdueChore_IsCountedInTheDigestRatherThanRemindedAlone()
    {
        SeedChore("daily", null, DateTime.UtcNow.AddDays(-3));

        using var scope = _serviceProvider.CreateScope();
        var result = await CreateService(scope).GetUpcomingAsync(TenantId, UserId, days: 14);

        result.Should().NotContain(r => r.Key.StartsWith("chore:"));
        result.Should().ContainSingle(r => r.Key.StartsWith("task:"))
            .Which.Body.Should().Contain("1 overdue chore(s)");
    }

    [Fact]
    public async Task GetUpcoming_ResultsAreOrderedByFireTime()
    {
        using var scope = _serviceProvider.CreateScope();
        var result = await CreateService(scope).GetUpcomingAsync(TenantId, UserId, days: 14);

        result.Should().BeInAscendingOrder(r => r.FireAtUtc);
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
