using System.Text.Json;
using Famick.HomeManagement.Core.Helpers;
using Famick.HomeManagement.Domain.Entities;
using FluentAssertions;

namespace Famick.HomeManagement.Tests.Unit.Helpers;

/// <summary>
/// How a chore's members are read from its config, and who is reminded of it.
/// </summary>
public class ChoreAssigneesTests
{
    private static readonly Guid Alice = Guid.Parse("00000000-0000-0000-0000-0000000000a1");
    private static readonly Guid Bob = Guid.Parse("00000000-0000-0000-0000-0000000000b2");
    private static readonly Guid Carol = Guid.Parse("00000000-0000-0000-0000-0000000000c3");

    private static readonly IReadOnlySet<Guid> Everyone = new HashSet<Guid> { Alice, Bob, Carol };

    [Fact]
    public void A_json_list_is_read_in_its_order()
    {
        ChoreAssignees.ParseUserIds(JsonSerializer.Serialize(new[] { Carol, Alice })).Should().Equal(Carol, Alice);
    }

    [Fact]
    public void A_json_list_with_space_around_it_is_read_the_same()
    {
        var json = JsonSerializer.Serialize(new[] { Carol, Alice });

        ChoreAssignees.ParseUserIds($"  {json}\n").Should().Equal(ChoreAssignees.ParseUserIds(json));
    }

    [Fact]
    public void A_comma_separated_list_is_read_in_its_order_however_each_id_is_spelled()
    {
        ChoreAssignees.ParseUserIds($" {Bob} ,{{{Alice}}},{Carol.ToString("N").ToUpperInvariant()}")
            .Should().Equal(Bob, Alice, Carol);
    }

    [Fact]
    public void Entries_that_are_not_ids_are_skipped()
    {
        ChoreAssignees.ParseUserIds($"nobody,{Alice},,").Should().Equal(Alice);
        ChoreAssignees.ParseUserIds($"[x,{Bob}").Should().Equal(Bob);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("[]")]
    public void An_empty_config_lists_nobody(string? config)
    {
        ChoreAssignees.ParseUserIds(config).Should().BeEmpty();
    }

    [Fact]
    public void Only_a_shared_chore_has_shared_members()
    {
        var config = JsonSerializer.Serialize(new[] { Alice, Bob });

        ChoreAssignees.SharedMembers(new Chore { AssignmentType = "shared", AssignmentConfig = config }).Should().Equal(Alice, Bob);
        ChoreAssignees.SharedMembers(new Chore { AssignmentType = "round-robin", AssignmentConfig = config }).Should().BeEmpty();
    }

    private static Chore SharedChore(params Guid[] members) =>
        new() { AssignmentType = "shared", AssignmentConfig = JsonSerializer.Serialize(members) };

    [Fact]
    public void A_shared_chore_reminds_each_of_its_members_and_nobody_else()
    {
        var chore = SharedChore(Alice, Bob);

        ChoreAssignees.Reminds(chore, Alice, Everyone).Should().BeTrue();
        ChoreAssignees.Reminds(chore, Bob, Everyone).Should().BeTrue();
        ChoreAssignees.Reminds(chore, Carol, Everyone).Should().BeFalse();
    }

    [Fact]
    public void A_shared_chore_reminds_only_its_members_still_active()
    {
        var chore = SharedChore(Alice, Bob);
        var active = new HashSet<Guid> { Bob, Carol };

        ChoreAssignees.Reminds(chore, Bob, active).Should().BeTrue();
        ChoreAssignees.Reminds(chore, Alice, active).Should().BeFalse();
        ChoreAssignees.Reminds(chore, Carol, active).Should().BeFalse();
    }

    [Fact]
    public void A_shared_chore_none_of_whose_members_is_still_active_reminds_everyone()
    {
        var chore = SharedChore(Alice, Bob);
        var active = new HashSet<Guid> { Carol };

        ChoreAssignees.Reminds(chore, Carol, active).Should().BeTrue();
    }

    [Fact]
    public void Any_other_chore_reminds_whoever_is_next_or_everyone_when_nobody_is()
    {
        var assigned = new Chore { AssignmentType = "round-robin", NextExecutionAssignedToUserId = Bob };
        var unassigned = new Chore();

        ChoreAssignees.Reminds(assigned, Bob, Everyone).Should().BeTrue();
        ChoreAssignees.Reminds(assigned, Alice, Everyone).Should().BeFalse();
        ChoreAssignees.Reminds(unassigned, Alice, Everyone).Should().BeTrue();
    }
}
