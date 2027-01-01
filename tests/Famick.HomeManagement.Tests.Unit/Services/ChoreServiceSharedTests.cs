using System.Text.Json;
using Famick.HomeManagement.Core.DTOs.Chores;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Core.Scheduling;
using Famick.HomeManagement.Core.Validators.Chores;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Infrastructure.Services;
using FluentAssertions;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Famick.HomeManagement.Tests.Unit.Services;

/// <summary>
/// A shared chore is assigned to all of its members at once: nobody is next, and doing it,
/// skipping it or undoing either leaves it assigned to all of them.
/// </summary>
public class ChoreServiceSharedTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid OtherTenantId = Guid.Parse("00000000-0000-0000-0000-000000000002");
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    private static readonly Guid Alice = Guid.Parse("00000000-0000-0000-0000-0000000000a1");
    private static readonly Guid Bob = Guid.Parse("00000000-0000-0000-0000-0000000000b2");
    private static readonly Guid Carol = Guid.Parse("00000000-0000-0000-0000-0000000000c3");
    private static readonly Guid Dave = Guid.Parse("00000000-0000-0000-0000-0000000000d4");
    private static readonly Guid Stranger = Guid.Parse("00000000-0000-0000-0000-0000000000e5");

    private readonly HomeManagementDbContext _db;
    private readonly ChoreService _service;
    private Guid? _signedIn;

    public ChoreServiceSharedTests()
    {
        var options = new DbContextOptionsBuilder<HomeManagementDbContext>()
            .UseInMemoryDatabase($"chore-shared-{Guid.NewGuid()}")
            .Options;
        var tenantProvider = new Mock<ITenantProvider>();
        tenantProvider.Setup(p => p.TenantId).Returns(TenantId);
        tenantProvider.Setup(p => p.UserId).Returns(() => _signedIn);

        _db = new HomeManagementDbContext(options, tenantProvider.Object);
        _db.Tenants.Add(new Tenant { Id = TenantId, Name = "Test Home", TimeZoneId = "America/New_York" });
        _db.Users.Add(new User { Id = Alice, TenantId = TenantId, IsActive = true, FirstName = "Alice", LastName = "Adams" });
        _db.Users.Add(new User { Id = Bob, TenantId = TenantId, IsActive = true, FirstName = "Bob", LastName = "Brown" });
        _db.Users.Add(new User { Id = Carol, TenantId = TenantId, IsActive = true, FirstName = "Carol", LastName = "" });
        _db.Users.Add(new User { Id = Dave, TenantId = TenantId, IsActive = false, FirstName = "Dave", LastName = "Davis" });
        _db.Users.Add(new User { Id = Stranger, TenantId = OtherTenantId, IsActive = true, FirstName = "Sam" });
        _db.SaveChanges();
        _service = new ChoreService(_db, tenantProvider.Object, Mock.Of<IReminderSyncPushService>(), NullLogger<ChoreService>.Instance);
    }

    public void Dispose() => _db.Dispose();

    private static DateOnly Today => HouseholdTimeZone.LocalDate(DateTime.UtcNow, NewYork);

    private static string Members(params Guid[] userIds) => JsonSerializer.Serialize(userIds);

    private Task<ChoreDto> CreateAsync(string? type, string? config, string name = "Dishes") =>
        _service.CreateAsync(new CreateChoreRequest
        {
            Name = name,
            PeriodType = "daily",
            AssignmentType = type,
            AssignmentConfig = config
        });

    private Task<ChoreDto> UpdateAsync(Guid id, string? type, string? config) =>
        _service.UpdateAsync(id, new UpdateChoreRequest
        {
            Name = "Dishes",
            PeriodType = "daily",
            AssignmentType = type,
            AssignmentConfig = config
        });

    private async Task<ChoreDto> ReloadAsync(Guid id) => (await _service.GetByIdAsync(id))!;

    [Theory]
    [InlineData("shared")]
    [InlineData(" Shared ")]
    public void The_request_validators_accept_a_shared_assignment(string type)
    {
        new CreateChoreRequestValidator()
            .Validate(new CreateChoreRequest { Name = "Dishes", PeriodType = "daily", AssignmentType = type, AssignmentConfig = Members(Alice, Bob) })
            .IsValid.Should().BeTrue();
        new UpdateChoreRequestValidator()
            .Validate(new UpdateChoreRequest { Name = "Dishes", PeriodType = "daily", AssignmentType = type, AssignmentConfig = Members(Alice, Bob) })
            .IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData("shared")]
    [InlineData(" SHARED ")]
    public async Task A_shared_chore_is_saved_in_its_usual_spelling_with_its_members_and_nobody_next(string sent)
    {
        var created = await CreateAsync(sent, Members(Alice, Bob));

        created.AssignmentType.Should().Be("shared");
        created.AssignmentConfig.Should().Be(Members(Alice, Bob));
        created.NextExecutionAssignedToUserId.Should().BeNull();
    }

    [Fact]
    public async Task One_chores_summary_is_the_one_in_the_list()
    {
        var shared = await CreateAsync("shared", Members(Alice, Bob));
        await CreateAsync(null, null, "Vacuum");

        var summary = await _service.GetSummaryAsync(shared.Id);

        summary!.AssignedToUserName.Should().NotBeNullOrEmpty();
        summary.Should().BeEquivalentTo((await _service.ListAsync()).Single(c => c.Id == shared.Id));
        (await _service.GetSummaryAsync(Guid.NewGuid())).Should().BeNull();
    }

    [Fact]
    public async Task A_shared_chore_sent_comma_separated_is_saved_as_a_json_list()
    {
        var created = await CreateAsync("shared", $"{Alice},{Bob}");

        created.AssignmentConfig.Should().Be(Members(Alice, Bob));
        created.NextExecutionAssignedToUserId.Should().BeNull();
    }

    [Fact]
    public async Task Sharing_a_chore_outside_the_household_is_refused()
    {
        foreach (var outsider in new[] { Stranger, Guid.NewGuid() })
        {
            var act = () => CreateAsync("shared", Members(Alice, outsider));

            (await act.Should().ThrowAsync<ValidationException>())
                .Which.Errors.Should().ContainSingle(e => e.PropertyName == nameof(CreateChoreRequest.AssignmentConfig));
        }

        (await _db.Chores.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_list_of_up_to_the_limit_is_accepted_and_one_over_it_is_refused()
    {
        var users = Enumerable.Range(0, Core.Helpers.ChoreAssignees.MaxListedUsers + 1)
            .Select(_ => new User { Id = Guid.NewGuid(), TenantId = TenantId, IsActive = true })
            .ToList();
        _db.Users.AddRange(users);
        await _db.SaveChangesAsync();
        var ids = users.Select(u => u.Id).ToArray();

        // A full JSON list of the limit fits the request validators' length cap, so the count is
        // the limit an app meets; the service checks it itself.
        Members(ids.Take(Core.Helpers.ChoreAssignees.MaxListedUsers).ToArray()).Length.Should().BeLessThanOrEqualTo(4000);
        foreach (var type in new[] { "shared", "round-robin" })
        {
            (await CreateAsync(type, string.Join(",", ids.Take(Core.Helpers.ChoreAssignees.MaxListedUsers)), $"{type} at the limit"))
                .AssignmentType.Should().Be(type);

            var act = () => CreateAsync(type, string.Join(",", ids), $"{type} over the limit");
            (await act.Should().ThrowAsync<ValidationException>())
                .Which.Errors.Should().ContainSingle(e => e.PropertyName == nameof(CreateChoreRequest.AssignmentConfig));
        }
    }

    [Fact]
    public async Task Editing_a_shared_chore_to_list_a_member_twice_keeps_them_once()
    {
        var created = await CreateAsync("shared", Members(Alice, Bob));

        var edited = await UpdateAsync(created.Id, "shared", Members(Bob, Alice, Bob));

        edited.AssignmentConfig.Should().Be(Members(Bob, Alice));
        edited.NextExecutionAssignedToUserId.Should().BeNull();
    }

    [Fact]
    public async Task A_list_over_the_limit_only_because_of_repeats_is_accepted()
    {
        var repeated = Enumerable.Repeat(Alice, Core.Helpers.ChoreAssignees.MaxListedUsers).Append(Bob).ToArray();

        (await CreateAsync("shared", string.Join(",", repeated))).AssignmentConfig.Should().Be(Members(Alice, Bob));
    }

    [Fact]
    public void The_request_validators_refuse_an_assignment_config_over_4000_characters()
    {
        var tooLong = new string('a', 4001);

        new CreateChoreRequestValidator()
            .Validate(new CreateChoreRequest { Name = "Dishes", PeriodType = "daily", AssignmentType = "shared", AssignmentConfig = tooLong })
            .Errors.Should().ContainSingle(e => e.PropertyName == nameof(CreateChoreRequest.AssignmentConfig));
        new UpdateChoreRequestValidator()
            .Validate(new UpdateChoreRequest { Name = "Dishes", PeriodType = "daily", AssignmentType = "shared", AssignmentConfig = tooLong })
            .Errors.Should().ContainSingle(e => e.PropertyName == nameof(UpdateChoreRequest.AssignmentConfig));
        new CreateChoreRequestValidator()
            .Validate(new CreateChoreRequest { Name = "Dishes", PeriodType = "daily", AssignmentType = "shared", AssignmentConfig = new string('a', 4000) })
            .IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData("shared", "[]")]
    [InlineData("shared", "not-an-id, also-not")]
    [InlineData("round-robin", "[]")]
    [InlineData("round-robin", ",,")]
    [InlineData("shared", null)]
    public async Task A_list_that_names_nobody_is_saved_as_unassigned(string type, string? config)
    {
        var created = await CreateAsync(type, config);

        created.AssignmentType.Should().BeNull();
        created.AssignmentConfig.Should().BeNull();
        created.NextExecutionAssignedToUserId.Should().BeNull();

        var assigned = await CreateAsync("shared", Members(Alice, Bob), "Bins");
        var edited = await UpdateAsync(assigned.Id, type, config);
        edited.AssignmentType.Should().BeNull();
        edited.AssignmentConfig.Should().BeNull();
    }

    [Fact]
    public async Task An_inactive_member_can_be_one_of_a_shared_chores_members()
    {
        (await CreateAsync("shared", Members(Alice, Dave))).AssignmentConfig.Should().Be(Members(Alice, Dave));
    }

    [Fact]
    public async Task A_shared_chore_whose_members_include_a_since_deleted_user_can_still_be_saved()
    {
        var gone = Guid.NewGuid();
        _db.Users.Add(new User { Id = gone, TenantId = TenantId, IsActive = true });
        await _db.SaveChangesAsync();
        var created = await CreateAsync("shared", Members(Alice, gone));
        _db.Users.Remove(await _db.Users.SingleAsync(u => u.Id == gone));
        await _db.SaveChangesAsync();

        var edited = await UpdateAsync(created.Id, "shared", Members(gone, Alice));

        edited.AssignmentConfig.Should().Be(Members(gone, Alice));
    }

    [Fact]
    public async Task Changing_a_rotation_to_shared_leaves_nobody_next()
    {
        var created = await CreateAsync("round-robin", Members(Alice, Bob));
        created.NextExecutionAssignedToUserId.Should().Be(Alice);

        var shared = await UpdateAsync(created.Id, "shared", Members(Alice, Bob));

        shared.AssignmentType.Should().Be("shared");
        shared.NextExecutionAssignedToUserId.Should().BeNull();
    }

    [Fact]
    public async Task Changing_a_shared_chore_to_take_turns_starts_with_its_first_member()
    {
        var created = await CreateAsync("shared", Members(Bob, Alice));

        (await UpdateAsync(created.Id, "round-robin", Members(Bob, Alice))).NextExecutionAssignedToUserId.Should().Be(Bob);
    }

    [Fact]
    public async Task Doing_a_shared_chore_leaves_it_assigned_to_all_of_its_members()
    {
        var created = await CreateAsync("shared", Members(Alice, Bob, Carol));

        foreach (var doer in new[] { Bob, Alice, Stranger })
        {
            _signedIn = doer;
            await _service.ExecuteChoreAsync(created.Id, new ExecuteChoreRequest());

            var reloaded = await ReloadAsync(created.Id);
            reloaded.AssignmentType.Should().Be("shared");
            reloaded.AssignmentConfig.Should().Be(Members(Alice, Bob, Carol));
            reloaded.NextExecutionAssignedToUserId.Should().BeNull();
        }

        (await _db.ChoresLog.ToListAsync()).Should().OnlyContain(l => !l.AssignmentChanged && l.PreviousAssignedToUserId == null);
    }

    [Fact]
    public async Task Doing_a_shared_chore_is_done_for_everyone_and_moves_its_due_date_on()
    {
        var created = await CreateAsync("shared", Members(Alice, Bob));
        created.NextDueDate.Should().Be(Today);
        _signedIn = Bob;

        var log = await _service.ExecuteChoreAsync(created.Id, new ExecuteChoreRequest());

        log.DoneByUserId.Should().Be(Bob);
        (await ReloadAsync(created.Id)).NextDueDate.Should().Be(Today.AddDays(1));
    }

    [Fact]
    public async Task Skipping_a_shared_chore_moves_its_due_date_and_leaves_its_assignment_alone()
    {
        var created = await CreateAsync("shared", Members(Alice, Bob));

        await _service.SkipChoreAsync(created.Id, new SkipChoreRequest());

        var reloaded = await ReloadAsync(created.Id);
        reloaded.NextDueDate.Should().Be(Today.AddDays(1));
        reloaded.AssignmentConfig.Should().Be(Members(Alice, Bob));
        reloaded.NextExecutionAssignedToUserId.Should().BeNull();
        (await _db.ChoresLog.SingleAsync()).AssignmentChanged.Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Undoing_a_completion_or_skip_of_a_shared_chore_leaves_its_assignment_alone(bool skipped)
    {
        var created = await CreateAsync("shared", Members(Alice, Bob));
        _signedIn = Alice;
        if (skipped)
            await _service.SkipChoreAsync(created.Id, new SkipChoreRequest());
        else
            await _service.ExecuteChoreAsync(created.Id, new ExecuteChoreRequest());
        var entry = await _db.ChoresLog.SingleAsync();

        await _service.UndoExecutionAsync(entry.Id);

        var reloaded = await ReloadAsync(created.Id);
        reloaded.NextDueDate.Should().Be(Today);
        reloaded.AssignmentConfig.Should().Be(Members(Alice, Bob));
        reloaded.NextExecutionAssignedToUserId.Should().BeNull();
    }

    [Fact]
    public async Task Undoing_a_turn_taken_before_the_chore_became_shared_leaves_nobody_next()
    {
        var created = await CreateAsync("round-robin", Members(Alice, Bob));
        _signedIn = Alice;
        var log = await _service.ExecuteChoreAsync(created.Id, new ExecuteChoreRequest());
        await UpdateAsync(created.Id, "shared", Members(Alice, Bob));

        await _service.UndoExecutionAsync(log.Id);

        (await ReloadAsync(created.Id)).NextExecutionAssignedToUserId.Should().BeNull();
    }

    [Fact]
    public async Task A_shared_chore_cannot_be_given_a_next_assignee()
    {
        var created = await CreateAsync("shared", Members(Alice, Bob));

        var act = () => _service.AssignNextExecutionAsync(created.Id, Alice);

        (await act.Should().ThrowAsync<ValidationException>())
            .Which.Errors.Should().ContainSingle(e => e.PropertyName == "userId");
        (await _db.Chores.AsNoTracking().SingleAsync()).NextExecutionAssignedToUserId.Should().BeNull();

        await _service.AssignNextExecutionAsync(created.Id, null);
        (await _db.Chores.AsNoTracking().SingleAsync()).NextExecutionAssignedToUserId.Should().BeNull();
    }

    [Fact]
    public async Task The_list_names_a_shared_chores_members_in_order_and_nobody_next()
    {
        var gone = Guid.NewGuid();
        _db.Users.Add(new User { Id = gone, TenantId = TenantId, IsActive = true, FirstName = "Gone" });
        await _db.SaveChangesAsync();
        await CreateAsync("shared", Members(Bob, Dave, gone, Alice));
        _db.Users.Remove(await _db.Users.SingleAsync(u => u.Id == gone));
        await _db.SaveChangesAsync();

        var summary = (await _service.ListAsync()).Single();

        summary.AssignmentType.Should().Be("shared");
        summary.AssignedUserNames.Should().Equal("Bob Brown", "Dave Davis", "Alice Adams");
        summary.AssignedUserIds.Should().Equal(Bob, Dave, gone, Alice);
        summary.AssignedToUserName.Should().Be("Bob Brown, Dave Davis, Alice Adams",
            "apps that show one assignee name still name a shared chore's members");
        summary.NextExecutionAssignedToUserId.Should().BeNull();
    }

    [Fact]
    public async Task The_list_names_a_rotations_members_and_whoever_is_next()
    {
        await CreateAsync("round-robin", $"{Carol},{Alice}");

        var summary = (await _service.ListAsync()).Single();

        summary.AssignmentType.Should().Be("round-robin");
        summary.AssignedUserNames.Should().Equal("Carol", "Alice Adams");
        summary.AssignedUserIds.Should().Equal(Carol, Alice);
        summary.AssignedToUserName.Should().Be("Carol");
        summary.NextExecutionAssignedToUserId.Should().Be(Carol);
    }

    [Fact]
    public async Task The_list_names_no_members_for_a_chore_assigned_to_one_member_or_nobody()
    {
        await CreateAsync("specific-user", Alice.ToString(), "Mow");
        await CreateAsync(null, null, "Sweep");

        var summaries = await _service.ListAsync();

        summaries.Should().OnlyContain(s => s.AssignedUserNames.Count == 0 && s.AssignedUserIds.Count == 0);
        summaries.Single(s => s.Name == "Mow").AssignedToUserName.Should().Be("Alice Adams");
        summaries.Single(s => s.Name == "Mow").NextExecutionAssignedToUserId.Should().Be(Alice);
        summaries.Single(s => s.Name == "Mow").AssignmentType.Should().Be("specific-user");
        summaries.Single(s => s.Name == "Sweep").AssignmentType.Should().BeNull();
    }

    [Fact]
    public async Task Filtering_by_assignee_includes_a_shared_chore_for_each_of_its_members_only()
    {
        await CreateAsync("shared", Members(Alice, Bob), "Dishes");
        await CreateAsync("specific-user", Carol.ToString(), "Mow");
        await CreateAsync("round-robin", Members(Bob, Alice), "Bins");

        (await _service.ListAsync(new ChoreFilterRequest { AssignedToUserId = Alice }))
            .Select(s => s.Name).Should().BeEquivalentTo("Dishes");
        (await _service.ListAsync(new ChoreFilterRequest { AssignedToUserId = Bob }))
            .Select(s => s.Name).Should().BeEquivalentTo("Dishes", "Bins");
        (await _service.ListAsync(new ChoreFilterRequest { AssignedToUserId = Carol }))
            .Select(s => s.Name).Should().BeEquivalentTo("Mow");
    }
}
