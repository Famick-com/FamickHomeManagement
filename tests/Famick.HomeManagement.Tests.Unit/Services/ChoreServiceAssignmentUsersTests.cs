using System.Text.Json;
using Famick.HomeManagement.Core.DTOs.Chores;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Infrastructure.Services;
using Famick.HomeManagement.Web.Middleware;
using FluentAssertions;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Famick.HomeManagement.Tests.Unit.Services;

/// <summary>
/// A chore is assigned only to its household's users, active or not, whichever way the app
/// sends the assignment.
/// </summary>
public class ChoreServiceAssignmentUsersTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid OtherTenantId = Guid.Parse("00000000-0000-0000-0000-000000000002");

    private readonly DbContextOptions<HomeManagementDbContext> _options;
    private readonly HomeManagementDbContext _db;
    private readonly ChoreService _service;
    private readonly Guid _alice;
    private readonly Guid _dave;
    private readonly Guid _stranger;

    public ChoreServiceAssignmentUsersTests()
    {
        _options = new DbContextOptionsBuilder<HomeManagementDbContext>()
            .UseInMemoryDatabase($"chore-assignment-users-{Guid.NewGuid()}")
            .Options;
        var tenantProvider = Mock.Of<ITenantProvider>(p => p.TenantId == TenantId);
        _db = new HomeManagementDbContext(_options, tenantProvider);
        _db.Tenants.Add(new Tenant { Id = TenantId, Name = "Test Home", TimeZoneId = "America/New_York" });
        _alice = AddUser(TenantId, active: true);
        _dave = AddUser(TenantId, active: false);
        _stranger = AddUser(OtherTenantId, active: true);
        _db.SaveChanges();
        _service = new ChoreService(_db, tenantProvider, Mock.Of<IReminderSyncPushService>(), NullLogger<ChoreService>.Instance);
    }

    public void Dispose() => _db.Dispose();

    private Guid AddUser(Guid tenantId, bool active)
    {
        var id = Guid.NewGuid();
        _db.Users.Add(new User { Id = id, TenantId = tenantId, IsActive = active });
        return id;
    }

    private static string Rotation(params Guid[] userIds) => JsonSerializer.Serialize(userIds);

    private Task<ChoreDto> CreateAsync(string? assignmentType, string? assignmentConfig) =>
        _service.CreateAsync(new CreateChoreRequest
        {
            Name = "Dishes",
            PeriodType = "daily",
            AssignmentType = assignmentType,
            AssignmentConfig = assignmentConfig
        });

    private Task<ChoreDto> UpdateAsync(Guid id, string? assignmentType, string? assignmentConfig) =>
        _service.UpdateAsync(id, new UpdateChoreRequest
        {
            Name = "Dishes",
            PeriodType = "daily",
            AssignmentType = assignmentType,
            AssignmentConfig = assignmentConfig
        });

    // How the web and the phone send each kind of assignment.
    public static TheoryData<string, Func<Guid, Guid, string>> Shapes => new()
    {
        { "round-robin", (first, second) => Rotation(first, second) },
        { "round-robin", (first, second) => $"{first},{second}" },
        { "specific-user", (_, user) => user.ToString() },
        { "specific-user", (_, user) => $"\"{user}\"" },
    };

    [Theory]
    [MemberData(nameof(Shapes))]
    public async Task Active_and_inactive_household_users_can_be_assigned(string type, Func<Guid, Guid, string> config)
    {
        // A rotation is saved as a JSON list however it's sent; one user is saved as sent.
        string Saved(Guid first, Guid second) => type == "round-robin" ? Rotation(first, second) : config(first, second);

        var created = await CreateAsync(type, config(_alice, _dave));

        created.AssignmentConfig.Should().Be(Saved(_alice, _dave));
        (await UpdateAsync(created.Id, type, config(_dave, _alice))).AssignmentConfig.Should().Be(Saved(_dave, _alice));
    }

    [Theory]
    [MemberData(nameof(Shapes))]
    public async Task Creating_a_chore_assigned_outside_the_household_is_refused(string type, Func<Guid, Guid, string> config)
    {
        foreach (var outsider in new[] { _stranger, Guid.NewGuid() })
        {
            var act = () => CreateAsync(type, config(_alice, outsider));

            (await act.Should().ThrowAsync<ValidationException>())
                .Which.Errors.Should().ContainSingle(e => e.PropertyName == nameof(CreateChoreRequest.AssignmentConfig));
        }

        (await _db.Chores.AnyAsync()).Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(Shapes))]
    public async Task Editing_a_chore_to_assign_it_outside_the_household_is_refused(string type, Func<Guid, Guid, string> config)
    {
        var created = await CreateAsync("specific-user", _alice.ToString());

        var act = () => UpdateAsync(created.Id, type, config(_alice, _stranger));

        await act.Should().ThrowAsync<ValidationException>();
        var chore = await _db.Chores.AsNoTracking().SingleAsync();
        chore.AssignmentConfig.Should().Be(_alice.ToString());
        chore.NextExecutionAssignedToUserId.Should().Be(_alice);
    }

    [Fact]
    public async Task A_chore_whose_rotation_names_a_since_deleted_user_can_still_be_saved()
    {
        var gone = AddUser(TenantId, active: true);
        await _db.SaveChangesAsync();
        var created = await CreateAsync("round-robin", Rotation(_alice, gone));
        _db.Users.Remove(await _db.Users.SingleAsync(u => u.Id == gone));
        await _db.SaveChangesAsync();

        var edited = await UpdateAsync(created.Id, "round-robin", Rotation(gone, _alice));

        edited.AssignmentConfig.Should().Be(Rotation(gone, _alice));
    }

    [Fact]
    public async Task The_next_turn_can_be_given_to_an_active_or_inactive_household_user()
    {
        var created = await CreateAsync("specific-user", _alice.ToString());

        await _service.AssignNextExecutionAsync(created.Id, _dave);

        (await _db.Chores.AsNoTracking().SingleAsync()).NextExecutionAssignedToUserId.Should().Be(_dave);
    }

    [Fact]
    public async Task Giving_the_next_turn_to_someone_outside_the_household_is_refused()
    {
        var created = await CreateAsync("specific-user", _alice.ToString());

        foreach (var outsider in new[] { _stranger, Guid.NewGuid() })
        {
            var act = () => _service.AssignNextExecutionAsync(created.Id, outsider);

            (await act.Should().ThrowAsync<ValidationException>())
                .Which.Errors.Should().ContainSingle(e => e.PropertyName == "userId");
        }

        (await _db.Chores.AsNoTracking().SingleAsync()).NextExecutionAssignedToUserId.Should().Be(_alice);
    }

    [Fact]
    public async Task A_completion_can_name_an_active_or_inactive_household_user()
    {
        var created = await CreateAsync(null, null);

        (await _service.ExecuteChoreAsync(created.Id, new ExecuteChoreRequest { DoneByUserId = _dave }))
            .DoneByUserId.Should().Be(_dave);
    }

    [Fact]
    public async Task A_completion_naming_someone_outside_the_household_is_refused()
    {
        var created = await CreateAsync(null, null);

        foreach (var outsider in new[] { _stranger, Guid.NewGuid() })
        {
            var act = () => _service.ExecuteChoreAsync(created.Id, new ExecuteChoreRequest { DoneByUserId = outsider });

            (await act.Should().ThrowAsync<ValidationException>())
                .Which.Errors.Should().ContainSingle(e => e.PropertyName == nameof(ExecuteChoreRequest.DoneByUserId));
        }

        (await _db.ChoresLog.AnyAsync()).Should().BeFalse();
    }

    /// <summary>
    /// Stores a chore as it is, for rows saved under legacy types.
    /// </summary>
    private async Task<Chore> StoreAsync(string? assignmentType, string? assignmentConfig, Guid? tenantId = null, Guid? assignee = null)
    {
        var chore = new Chore
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId ?? TenantId,
            Name = "Dishes",
            PeriodType = "daily",
            AssignmentType = assignmentType,
            AssignmentConfig = assignmentConfig,
            NextExecutionAssignedToUserId = assignee
        };
        _db.Chores.Add(chore);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        return chore;
    }

    public static TheoryData<string?> UnrecognisedTypes => new() { null, "none", "Round-Robin", "SPECIFIC-USER", "random" };

    [Theory]
    [MemberData(nameof(UnrecognisedTypes))]
    public async Task Ids_stored_under_an_unrecognised_type_are_checked_when_the_type_changes(string? storedType)
    {
        var chore = await StoreAsync(storedType, Rotation(_alice, _stranger));

        var act = () => UpdateAsync(chore.Id, "round-robin", Rotation(_alice, _stranger));

        await act.Should().ThrowAsync<ValidationException>();
        (await _db.Chores.AsNoTracking().SingleAsync()).AssignmentType.Should().Be(storedType);
    }

    [Fact]
    public async Task A_refused_assignment_is_a_bad_request_naming_the_assignment()
    {
        var chore = await StoreAsync("Round-Robin", Rotation(_stranger));
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        var middleware = new ExceptionHandlingMiddleware(
            _ => UpdateAsync(chore.Id, "round-robin", Rotation(_stranger)),
            NullLogger<ExceptionHandlingMiddleware>.Instance,
            Mock.Of<IHostEnvironment>());

        await middleware.InvokeAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        context.Response.Body.Position = 0;
        var body = JsonDocument.Parse(context.Response.Body).RootElement;
        body.GetProperty("errors").GetProperty(nameof(CreateChoreRequest.AssignmentConfig))[0].GetString()
            .Should().Be("Assignment ids must be household members");
    }

    [Theory]
    [InlineData(" Round-Robin ", "round-robin")]
    [InlineData("SPECIFIC-USER", "specific-user")]
    public async Task A_known_assignment_type_is_saved_in_its_usual_spelling_and_checked(string sent, string saved)
    {
        var config = saved == "round-robin" ? Rotation(_alice) : _alice.ToString();

        var created = await CreateAsync(sent, config);

        created.AssignmentType.Should().Be(saved);
        created.NextExecutionAssignedToUserId.Should().Be(_alice);
        var refused = () => CreateAsync(sent, saved == "round-robin" ? Rotation(_stranger) : _stranger.ToString());
        await refused.Should().ThrowAsync<ValidationException>();
    }

    [Fact]
    public async Task A_chore_with_no_assignment_type_keeps_no_assignment_config()
    {
        var created = await CreateAsync(null, Rotation(_stranger));

        created.AssignmentConfig.Should().BeNull();
        (await UpdateAsync(created.Id, "  ", Rotation(_stranger))).AssignmentConfig.Should().BeNull();
    }

    [Theory]
    [InlineData("none")]
    [InlineData("random")]
    public void The_request_validators_refuse_an_unknown_assignment_type(string type)
    {
        new Core.Validators.Chores.CreateChoreRequestValidator()
            .Validate(new CreateChoreRequest { Name = "Dishes", PeriodType = "daily", AssignmentType = type })
            .Errors.Should().ContainSingle(e => e.PropertyName == nameof(CreateChoreRequest.AssignmentType));
        new Core.Validators.Chores.UpdateChoreRequestValidator()
            .Validate(new UpdateChoreRequest { Name = "Dishes", PeriodType = "daily", AssignmentType = type })
            .Errors.Should().ContainSingle(e => e.PropertyName == nameof(UpdateChoreRequest.AssignmentType));
        new Core.Validators.Chores.CreateChoreRequestValidator()
            .Validate(new CreateChoreRequest { Name = "Dishes", PeriodType = "daily", AssignmentType = "Round-Robin" })
            .IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task Another_user_added_beside_one_already_in_the_rotation_is_checked()
    {
        var gone = Guid.NewGuid();
        var chore = await StoreAsync("round-robin", Rotation(_alice, gone), assignee: _alice);

        var act = () => UpdateAsync(chore.Id, "round-robin", Rotation(_alice, gone, _stranger));

        await act.Should().ThrowAsync<ValidationException>();
        (await UpdateAsync(chore.Id, "round-robin", Rotation(gone, _alice, _dave)))
            .AssignmentConfig.Should().Be(Rotation(gone, _alice, _dave));
    }

    [Fact]
    public async Task Without_a_household_on_the_request_the_chores_own_household_is_checked()
    {
        var chore = await StoreAsync("specific-user", _stranger.ToString(), tenantId: OtherTenantId, assignee: _stranger);
        var otherNeighbour = AddUser(OtherTenantId, active: true);
        await _db.SaveChangesAsync();
        await using var anyHousehold = new HomeManagementDbContext(_options, Mock.Of<ITenantProvider>(p => p.TenantId == null));
        var service = new ChoreService(anyHousehold, Mock.Of<ITenantProvider>(p => p.TenantId == null), Mock.Of<IReminderSyncPushService>(), NullLogger<ChoreService>.Instance);
        var edit = (Guid user) => service.UpdateAsync(chore.Id, new UpdateChoreRequest
        {
            Name = "Dishes", PeriodType = "daily", AssignmentType = "round-robin", AssignmentConfig = Rotation(_stranger, user)
        });

        await edit.Invoking(e => e(_alice)).Should().ThrowAsync<ValidationException>();
        await service.Invoking(s => s.AssignNextExecutionAsync(chore.Id, _alice)).Should().ThrowAsync<ValidationException>();
        await service.Invoking(s => s.ExecuteChoreAsync(chore.Id, new ExecuteChoreRequest { DoneByUserId = _alice }))
            .Should().ThrowAsync<ValidationException>();

        (await edit(otherNeighbour)).AssignmentConfig.Should().Be(Rotation(_stranger, otherNeighbour));
        await service.AssignNextExecutionAsync(chore.Id, otherNeighbour);
        (await service.ExecuteChoreAsync(chore.Id, new ExecuteChoreRequest { DoneByUserId = otherNeighbour }))
            .DoneByUserId.Should().Be(otherNeighbour);
    }

    [Fact]
    public async Task Without_a_household_on_the_request_a_new_chore_cannot_be_assigned()
    {
        await using var anyHousehold = new HomeManagementDbContext(_options, Mock.Of<ITenantProvider>(p => p.TenantId == null));
        var service = new ChoreService(anyHousehold, Mock.Of<ITenantProvider>(p => p.TenantId == null), Mock.Of<IReminderSyncPushService>(), NullLogger<ChoreService>.Instance);

        var act = () => service.CreateAsync(new CreateChoreRequest
        {
            Name = "Dishes", PeriodType = "daily", AssignmentType = "specific-user", AssignmentConfig = _alice.ToString()
        });

        await act.Should().ThrowAsync<ValidationException>();
    }

    [Fact]
    public async Task An_empty_id_is_not_a_household_user()
    {
        var rotation = () => CreateAsync("round-robin", Rotation(_alice, Guid.Empty));
        var specific = () => CreateAsync("specific-user", Guid.Empty.ToString());

        await rotation.Should().ThrowAsync<ValidationException>();
        await specific.Should().ThrowAsync<ValidationException>();
    }

    [Theory]
    [InlineData("round-robin")]
    [InlineData("shared")]
    public async Task A_list_naming_a_user_twice_is_saved_with_them_once_where_they_first_appear(string type)
    {
        (await CreateAsync(type, Rotation(_alice, _alice))).AssignmentConfig.Should().Be(Rotation(_alice));
        (await CreateAsync(type, $"{_dave},{_alice},{_dave.ToString().ToUpperInvariant()}"))
            .AssignmentConfig.Should().Be(Rotation(_dave, _alice));

        var act = () => CreateAsync(type, Rotation(_stranger, _stranger));
        await act.Should().ThrowAsync<ValidationException>();
    }

    [Fact]
    public async Task Editing_a_rotation_saved_with_a_user_twice_keeps_the_turn_with_whoever_has_it()
    {
        // Lists like this were accepted before members were kept to once, and apps send back what they read.
        var chore = await StoreAsync("round-robin", Rotation(_alice, _alice, _dave), assignee: _dave);

        var edited = await UpdateAsync(chore.Id, "round-robin", Rotation(_alice, _alice, _dave));

        edited.AssignmentConfig.Should().Be(Rotation(_alice, _dave));
        edited.NextExecutionAssignedToUserId.Should().Be(_dave);
    }

    [Fact]
    public async Task Dropping_a_repeat_from_a_rotation_keeps_a_next_assignee_from_outside_it()
    {
        // Dave was given the next turn by hand; the rotation itself is only Alice, written twice.
        var chore = await StoreAsync("round-robin", Rotation(_alice, _alice), assignee: _dave);

        var edited = await UpdateAsync(chore.Id, "round-robin", Rotation(_alice, _alice));

        edited.AssignmentConfig.Should().Be(Rotation(_alice));
        edited.NextExecutionAssignedToUserId.Should().Be(_dave);
    }

    // Spellings of an id that Guid.TryParse reads, and so the assignment would save.
    public static TheoryData<string, Func<Guid, string>> IdSpellings => new()
    {
        { "specific-user", id => $"{{{id}}}" },
        { "specific-user", id => $"  {id}  " },
        { "specific-user", id => $"\"{{{id}}}\"" },
        { "specific-user", id => id.ToString("N") },
        { "round-robin", id => $" {{{id}}} , {id.ToString().ToUpperInvariant()} " },
    };

    [Theory]
    [MemberData(nameof(IdSpellings))]
    public async Task An_id_is_checked_however_it_is_spelled(string type, Func<Guid, string> spell)
    {
        (await CreateAsync(type, spell(_alice))).NextExecutionAssignedToUserId.Should().Be(_alice);

        var act = () => CreateAsync(type, spell(_stranger));
        await act.Should().ThrowAsync<ValidationException>();
    }

    [Fact]
    public async Task A_rotation_that_starts_like_json_but_is_not_is_read_and_checked_as_a_list()
    {
        // Not valid JSON, so it's read as a comma-separated list: "[x" is skipped and the id kept.
        (await CreateAsync("round-robin", $"[x,{_alice}")).NextExecutionAssignedToUserId.Should().Be(_alice);

        var act = () => CreateAsync("round-robin", $"[x,{_stranger}");
        await act.Should().ThrowAsync<ValidationException>();
    }

    [Fact]
    public async Task An_assignment_without_users_needs_no_check()
    {
        (await CreateAsync(null, null)).NextExecutionAssignedToUserId.Should().BeNull();
        (await CreateAsync("round-robin", "[]")).NextExecutionAssignedToUserId.Should().BeNull();
    }
}
