using System.Text.Json;
using Famick.HomeManagement.Core.DTOs.Chores;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Core.Scheduling;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Infrastructure.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Famick.HomeManagement.Tests.Unit.Services;

/// <summary>
/// A round-robin chore moves to the next person each time it's done or skipped, and a skip moves
/// the due date on as a completion would. Undoing either puts both back.
/// </summary>
public class ChoreServiceRotationTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    private static readonly Guid Alice = Guid.Parse("00000000-0000-0000-0000-0000000000a1");
    private static readonly Guid Bob = Guid.Parse("00000000-0000-0000-0000-0000000000b2");
    private static readonly Guid Carol = Guid.Parse("00000000-0000-0000-0000-0000000000c3");

    private readonly HomeManagementDbContext _db;
    private readonly ChoreService _service;
    private Guid? _signedIn;

    public ChoreServiceRotationTests()
    {
        var options = new DbContextOptionsBuilder<HomeManagementDbContext>()
            .UseInMemoryDatabase($"chore-rotation-{Guid.NewGuid()}")
            .Options;
        var tenantProvider = new Mock<ITenantProvider>();
        tenantProvider.Setup(p => p.TenantId).Returns(TenantId);
        tenantProvider.Setup(p => p.UserId).Returns(() => _signedIn);

        _db = new HomeManagementDbContext(options, tenantProvider.Object);
        _db.Tenants.Add(new Tenant { Id = TenantId, Name = "Test Home", TimeZoneId = "America/New_York" });
        foreach (var user in new[] { Alice, Bob, Carol })
            _db.Users.Add(new User { Id = user, TenantId = TenantId, IsActive = true });
        _db.SaveChanges();
        _service = new ChoreService(_db, tenantProvider.Object, Mock.Of<IReminderSyncPushService>(), NullLogger<ChoreService>.Instance);
    }

    public void Dispose() => _db.Dispose();

    private static DateOnly Today => HouseholdTimeZone.LocalDate(DateTime.UtcNow, NewYork);

    private Task<ChoreDto> CreateRoundRobinAsync(string periodType = "daily", int? periodDays = null, bool rollover = false) =>
        _service.CreateAsync(new CreateChoreRequest
        {
            Name = "Dishes",
            PeriodType = periodType,
            PeriodDays = periodDays,
            Rollover = rollover,
            AssignmentType = "round-robin",
            AssignmentConfig = JsonSerializer.Serialize(new[] { Alice, Bob, Carol })
        });

    private async Task<ChoreDto> ReloadAsync(Guid id) => (await _service.GetByIdAsync(id))!;

    // What the web posts (an empty ExecuteChoreRequest) and what the phone posts (its own request
    // type with both fields left null).
    public static TheoryData<string> AppRequestBodies => new() { "{}", """{"trackedTime":null,"doneByUserId":null}""" };

    private static ExecuteChoreRequest FromBody(string body) =>
        JsonSerializer.Deserialize<ExecuteChoreRequest>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    [Theory]
    [MemberData(nameof(AppRequestBodies))]
    public async Task Each_person_doing_their_turn_hands_it_to_the_next_and_back_to_the_first(string body)
    {
        var chore = await CreateRoundRobinAsync();
        chore.NextExecutionAssignedToUserId.Should().Be(Alice);

        var expected = new[] { Bob, Carol, Alice };
        var doers = new[] { Alice, Bob, Carol };
        for (var turn = 0; turn < doers.Length; turn++)
        {
            _signedIn = doers[turn];
            var log = await _service.ExecuteChoreAsync(chore.Id, FromBody(body));

            log.DoneByUserId.Should().Be(doers[turn], "an empty request is done by whoever is signed in");
            (await ReloadAsync(chore.Id)).NextExecutionAssignedToUserId.Should().Be(expected[turn]);
        }
    }

    [Fact]
    public async Task A_named_person_is_recorded_and_the_rotation_moves_on_from_them()
    {
        var chore = await CreateRoundRobinAsync();
        _signedIn = Alice;

        var log = await _service.ExecuteChoreAsync(chore.Id, new ExecuteChoreRequest { DoneByUserId = Bob });

        log.DoneByUserId.Should().Be(Bob);
        (await ReloadAsync(chore.Id)).NextExecutionAssignedToUserId.Should().Be(Carol);
    }

    [Fact]
    public async Task Someone_outside_the_rotation_doing_it_moves_it_on_from_whoever_had_it()
    {
        var chore = await CreateRoundRobinAsync();
        _signedIn = Guid.NewGuid();

        await _service.ExecuteChoreAsync(chore.Id, new ExecuteChoreRequest());

        (await ReloadAsync(chore.Id)).NextExecutionAssignedToUserId.Should().Be(Bob);
    }

    [Fact]
    public async Task Undoing_the_latest_completion_gives_the_turn_back_to_whoever_did_it()
    {
        var chore = await CreateRoundRobinAsync();
        _signedIn = Alice;
        var log = await _service.ExecuteChoreAsync(chore.Id, new ExecuteChoreRequest());

        await _service.UndoExecutionAsync(log.Id);

        var reloaded = await ReloadAsync(chore.Id);
        reloaded.NextExecutionAssignedToUserId.Should().Be(Alice);
        reloaded.NextDueDate.Should().Be(Today);
    }

    [Fact]
    public async Task A_skip_moves_a_daily_chore_to_tomorrow_and_the_turn_to_the_next_person()
    {
        var chore = await CreateRoundRobinAsync();
        chore.NextDueDate.Should().Be(Today);

        await _service.SkipChoreAsync(chore.Id, new SkipChoreRequest());

        var reloaded = await ReloadAsync(chore.Id);
        reloaded.NextDueDate.Should().Be(Today.AddDays(1));
        reloaded.NextExecutionAssignedToUserId.Should().Be(Bob);
    }

    [Fact]
    public async Task A_skip_moves_a_weekly_chore_to_the_next_week()
    {
        var weekday = Today.AddDays(2).DayOfWeek;
        var chore = await CreateRoundRobinAsync("weekly", (int)weekday);
        chore.NextDueDate.Should().Be(Today.AddDays(2));

        await _service.SkipChoreAsync(chore.Id, new SkipChoreRequest());

        (await ReloadAsync(chore.Id)).NextDueDate.Should().Be(Today.AddDays(9));
    }

    [Fact]
    public async Task A_skip_records_a_future_occurrence_as_the_one_it_was_for()
    {
        var weekday = Today.AddDays(2).DayOfWeek;
        var chore = await CreateRoundRobinAsync("weekly", (int)weekday);

        await _service.SkipChoreAsync(chore.Id, new SkipChoreRequest());

        var skip = await _db.ChoresLog.SingleAsync();
        skip.Skipped.Should().BeTrue();
        skip.ScheduledExecutionTime.Should().Be(chore.NextExecutionDate);
    }

    [Fact]
    public async Task A_skip_records_an_occurrence_already_due_as_handled_now()
    {
        var chore = await CreateRoundRobinAsync();
        var before = DateTime.UtcNow;

        await _service.SkipChoreAsync(chore.Id, new SkipChoreRequest());

        (await _db.ChoresLog.SingleAsync()).ScheduledExecutionTime
            .Should().BeOnOrAfter(before).And.BeOnOrBefore(DateTime.UtcNow);
    }

    [Fact]
    public async Task A_skip_ignores_an_occurrence_sent_by_the_client()
    {
        var chore = await CreateRoundRobinAsync();

        await _service.SkipChoreAsync(chore.Id, new SkipChoreRequest { ScheduledExecutionTime = DateTime.MaxValue });

        (await _db.ChoresLog.SingleAsync()).ScheduledExecutionTime.Should().NotBe(DateTime.MaxValue);
        (await ReloadAsync(chore.Id)).NextDueDate.Should().Be(Today.AddDays(1));
        (await _service.ListAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task A_skip_moves_an_overdue_daily_chore_past_today()
    {
        var chore = await CreateRoundRobinAsync();
        _signedIn = Alice;
        await _service.ExecuteChoreAsync(chore.Id, new ExecuteChoreRequest { TrackedTime = DateTime.UtcNow.AddDays(-5) });
        (await ReloadAsync(chore.Id)).IsOverdue.Should().BeTrue();

        await _service.SkipChoreAsync(chore.Id, new SkipChoreRequest());

        var reloaded = await ReloadAsync(chore.Id);
        reloaded.NextDueDate.Should().Be(Today.AddDays(1));
        reloaded.IsOverdue.Should().BeFalse();
    }

    [Fact]
    public async Task A_skip_moves_an_overdue_weekly_chore_to_its_next_weekday_after_today()
    {
        var weekday = Today.AddDays(-2).DayOfWeek;
        var chore = await CreateRoundRobinAsync("weekly", (int)weekday);
        _signedIn = Alice;
        await _service.ExecuteChoreAsync(chore.Id, new ExecuteChoreRequest { TrackedTime = DateTime.UtcNow.AddDays(-9) });
        (await ReloadAsync(chore.Id)).NextDueDate.Should().Be(Today.AddDays(-2));

        await _service.SkipChoreAsync(chore.Id, new SkipChoreRequest());

        (await ReloadAsync(chore.Id)).NextDueDate.Should().Be(Today.AddDays(5));
    }

    [Fact]
    public async Task A_skip_moves_a_rolled_over_chore_past_today()
    {
        var chore = await CreateRoundRobinAsync(rollover: true);
        _signedIn = Alice;
        await _service.ExecuteChoreAsync(chore.Id, new ExecuteChoreRequest { TrackedTime = DateTime.UtcNow.AddDays(-5) });
        (await ReloadAsync(chore.Id)).NextDueDate.Should().Be(Today, "a missed rollover chore moves to today");

        await _service.SkipChoreAsync(chore.Id, new SkipChoreRequest());

        var reloaded = await ReloadAsync(chore.Id);
        reloaded.NextDueDate.Should().Be(Today.AddDays(1));
        reloaded.IsOverdue.Should().BeFalse();
    }

    [Fact]
    public async Task Undoing_a_skip_puts_the_due_date_and_the_turn_back()
    {
        var chore = await CreateRoundRobinAsync();
        await _service.SkipChoreAsync(chore.Id, new SkipChoreRequest());
        var skip = await _db.ChoresLog.SingleAsync();

        await _service.UndoExecutionAsync(skip.Id);

        var reloaded = await ReloadAsync(chore.Id);
        reloaded.NextDueDate.Should().Be(Today);
        reloaded.NextExecutionAssignedToUserId.Should().Be(Alice);
    }

    [Fact]
    public async Task Undoing_a_completion_restores_exactly_who_had_the_turn_before()
    {
        // Alice had the turn and Bob did it, so it went to Carol. Undo gives it back to Alice, not Bob.
        var chore = await CreateRoundRobinAsync();
        _signedIn = Bob;
        var log = await _service.ExecuteChoreAsync(chore.Id, new ExecuteChoreRequest());
        (await ReloadAsync(chore.Id)).NextExecutionAssignedToUserId.Should().Be(Carol);

        await _service.UndoExecutionAsync(log.Id);

        (await ReloadAsync(chore.Id)).NextExecutionAssignedToUserId.Should().Be(Alice);
    }

    [Fact]
    public async Task A_skip_of_a_manual_chore_with_no_due_date_moves_the_turn_and_undo_puts_it_back()
    {
        var chore = await CreateRoundRobinAsync("manually");
        chore.NextDueDate.Should().BeNull();

        await _service.SkipChoreAsync(chore.Id, new SkipChoreRequest());
        var skip = await _db.ChoresLog.SingleAsync();
        skip.ScheduledExecutionTime.Should().BeNull();
        (await ReloadAsync(chore.Id)).NextExecutionAssignedToUserId.Should().Be(Bob);

        await _service.UndoExecutionAsync(skip.Id);

        (await ReloadAsync(chore.Id)).NextExecutionAssignedToUserId.Should().Be(Alice);
    }

    [Fact]
    public async Task Undoing_a_skip_gives_the_turn_back_to_someone_assigned_outside_the_rotation()
    {
        var dave = Guid.NewGuid();
        _db.Users.Add(new User { Id = dave, TenantId = TenantId, IsActive = true });
        var chore = await CreateRoundRobinAsync();
        (await _db.Chores.SingleAsync()).NextExecutionAssignedToUserId = dave;
        await _db.SaveChangesAsync();

        await _service.SkipChoreAsync(chore.Id, new SkipChoreRequest());
        var skip = await _db.ChoresLog.SingleAsync();
        skip.PreviousAssignedToUserId.Should().Be(dave);
        (await ReloadAsync(chore.Id)).NextExecutionAssignedToUserId.Should().Be(Alice);

        await _service.UndoExecutionAsync(skip.Id);

        (await ReloadAsync(chore.Id)).NextExecutionAssignedToUserId.Should().Be(dave);
    }

    [Fact]
    public async Task Undoing_when_the_previous_assignee_was_deleted_succeeds_and_leaves_the_turn_alone()
    {
        var chore = await CreateRoundRobinAsync();
        await _service.SkipChoreAsync(chore.Id, new SkipChoreRequest());
        _db.Users.Remove(await _db.Users.SingleAsync(u => u.Id == Alice));
        await _db.SaveChangesAsync();
        var skip = await _db.ChoresLog.SingleAsync();

        await _service.UndoExecutionAsync(skip.Id);

        (await _db.ChoresLog.SingleAsync()).Undone.Should().BeTrue();
        (await ReloadAsync(chore.Id)).NextExecutionAssignedToUserId.Should().Be(Bob);
    }

    [Fact]
    public async Task Undoing_when_the_previous_assignee_left_the_rotation_gives_them_the_turn_back()
    {
        var chore = await CreateRoundRobinAsync();
        _signedIn = Alice;
        var log = await _service.ExecuteChoreAsync(chore.Id, new ExecuteChoreRequest());
        // The rotation is edited to drop Alice; the edit itself hands the turn to its first person.
        var entity = await _db.Chores.SingleAsync();
        entity.AssignmentConfig = JsonSerializer.Serialize(new[] { Bob, Carol });
        entity.NextExecutionAssignedToUserId = Bob;
        await _db.SaveChangesAsync();

        await _service.UndoExecutionAsync(log.Id);

        (await ReloadAsync(chore.Id)).NextExecutionAssignedToUserId.Should().Be(Alice);

        // The next turn moves on into the rotation as it now is.
        _signedIn = Alice;
        await _service.ExecuteChoreAsync(chore.Id, new ExecuteChoreRequest());
        (await ReloadAsync(chore.Id)).NextExecutionAssignedToUserId.Should().Be(Bob);
    }

    private Task<ChoreDto> EditAsync(Guid id, string? assignmentType, string? assignmentConfig, string name = "Dishes") =>
        _service.UpdateAsync(id, new UpdateChoreRequest
        {
            Name = name,
            PeriodType = "daily",
            AssignmentType = assignmentType,
            AssignmentConfig = assignmentConfig
        });

    private static string Rotation(params Guid[] userIds) => JsonSerializer.Serialize(userIds);

    private async Task<ChoreDto> CreateWithBobsTurnAsync()
    {
        var chore = await CreateRoundRobinAsync();
        _signedIn = Alice;
        await _service.ExecuteChoreAsync(chore.Id, new ExecuteChoreRequest());
        (await ReloadAsync(chore.Id)).NextExecutionAssignedToUserId.Should().Be(Bob);
        return chore;
    }

    [Fact]
    public async Task Editing_a_chore_without_touching_its_rotation_leaves_the_turn_where_it_is()
    {
        var chore = await CreateWithBobsTurnAsync();

        var edited = await EditAsync(chore.Id, "round-robin", Rotation(Alice, Bob, Carol), name: "Wash up");

        edited.Name.Should().Be("Wash up");
        edited.NextExecutionAssignedToUserId.Should().Be(Bob);
    }

    [Fact]
    public async Task Changing_the_rotation_keeps_the_turn_with_someone_still_in_it()
    {
        var chore = await CreateWithBobsTurnAsync();

        (await EditAsync(chore.Id, "round-robin", Rotation(Carol, Bob)))
            .NextExecutionAssignedToUserId.Should().Be(Bob);
    }

    [Fact]
    public async Task Taking_whoever_has_the_turn_out_of_the_rotation_gives_it_to_its_first_person()
    {
        var chore = await CreateWithBobsTurnAsync();

        (await EditAsync(chore.Id, "round-robin", Rotation(Carol, Alice)))
            .NextExecutionAssignedToUserId.Should().Be(Carol);
    }

    [Fact]
    public async Task Changing_the_assignment_type_starts_the_assignment_again()
    {
        var chore = await CreateWithBobsTurnAsync();

        (await EditAsync(chore.Id, "specific-user", Carol.ToString()))
            .NextExecutionAssignedToUserId.Should().Be(Carol);
        (await EditAsync(chore.Id, "round-robin", Rotation(Alice, Bob, Carol)))
            .NextExecutionAssignedToUserId.Should().Be(Alice, "Carol had it as the specific user, not as a turn");
        (await EditAsync(chore.Id, null, null))
            .NextExecutionAssignedToUserId.Should().BeNull();
    }

    [Fact]
    public async Task Editing_leaves_the_turn_with_someone_assigned_outside_an_unchanged_rotation()
    {
        var dave = Guid.NewGuid();
        _db.Users.Add(new User { Id = dave, TenantId = TenantId, IsActive = true });
        var chore = await CreateRoundRobinAsync();
        (await _db.Chores.SingleAsync()).NextExecutionAssignedToUserId = dave;
        await _db.SaveChangesAsync();

        (await EditAsync(chore.Id, "round-robin", Rotation(Alice, Bob, Carol), name: "Wash up"))
            .NextExecutionAssignedToUserId.Should().Be(dave);
    }

    public static TheoryData<bool> LegacyEntries => new() { false, true };

    [Theory]
    [MemberData(nameof(LegacyEntries))]
    public async Task Undoing_an_entry_saved_before_entries_kept_the_turn_leaves_it_alone(bool skipped)
    {
        var chore = await CreateRoundRobinAsync();
        (await _db.Chores.SingleAsync()).NextExecutionAssignedToUserId = Bob;
        var legacy = new ChoreLog
        {
            Id = Guid.NewGuid(), TenantId = TenantId, ChoreId = chore.Id, Skipped = skipped,
            TrackedTime = skipped ? null : DateTime.UtcNow,
            ScheduledExecutionTime = skipped ? DateTime.UtcNow : null,
            DoneByUserId = skipped ? null : Alice
        };
        _db.ChoresLog.Add(legacy);
        await _db.SaveChangesAsync();

        await _service.UndoExecutionAsync(legacy.Id);

        (await ReloadAsync(chore.Id)).NextExecutionAssignedToUserId.Should().Be(Bob);
    }

    [Fact]
    public async Task Undoing_an_older_entry_leaves_the_rotation_where_later_turns_put_it()
    {
        var chore = await CreateRoundRobinAsync();
        _signedIn = Alice;
        var first = await _service.ExecuteChoreAsync(chore.Id, new ExecuteChoreRequest());
        _signedIn = Bob;
        await _service.ExecuteChoreAsync(chore.Id, new ExecuteChoreRequest());

        await _service.UndoExecutionAsync(first.Id);

        (await ReloadAsync(chore.Id)).NextExecutionAssignedToUserId.Should().Be(Carol);
    }
}
