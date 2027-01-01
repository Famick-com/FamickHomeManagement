using Famick.HomeManagement.Core.DTOs.Mcp;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.Infrastructure.Services;
using Famick.HomeManagement.TestSupport.Containers;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace Famick.HomeManagement.Tests.Integration.Mcp;

[Collection(McpCollection.Name)]
public class McpAccessTokenServiceTests
{
    private readonly McpSeed _seed;
    private readonly ManualClock _clock = new();

    public McpAccessTokenServiceTests(PostgresContainerFixture fixture)
    {
        _seed = new McpSeed(fixture);
    }

    [Fact]
    public async Task A_new_token_is_shown_once_and_kept_only_as_a_hash()
    {
        var member = await _seed.HouseholdAsync();

        var created = await _seed.TokenAsync(member);

        created.Token.Should().StartWith(McpAccessTokenService.TokenPrefix);
        await using var db = _seed.Context();
        var stored = await db.McpAccessTokens.SingleAsync(t => t.Id == created.Details.Id);
        stored.TokenHash.Should().Be(FeedTokens.Hash(created.Token));
        stored.DisplayPrefix.Should().Be(created.Token[..9]);
        stored.TenantId.Should().Be(member.TenantId);
        stored.UserId.Should().Be(member.UserId);
        created.Details.UserName.Should().Be("Pat Member");
    }

    [Fact]
    public async Task A_token_expires_in_ninety_days_unless_asked_otherwise()
    {
        var member = await _seed.HouseholdAsync();
        var now = _clock.GetUtcNow().UtcDateTime;

        (await CreateAsync(member, new() { Name = "a" })).Created!.Details.ExpiresAt.Should().BeCloseTo(now.AddDays(90), TimeSpan.FromSeconds(1));
        (await CreateAsync(member, new() { Name = "b", ExpiresInDays = 7 })).Created!.Details.ExpiresAt.Should().BeCloseTo(now.AddDays(7), TimeSpan.FromSeconds(1));
        (await CreateAsync(member, new() { Name = "c", NeverExpires = true })).Created!.Details.ExpiresAt.Should().BeNull();
    }

    [Fact]
    public async Task A_token_stops_working_the_moment_it_expires()
    {
        var member = await _seed.HouseholdAsync();
        var token = (await CreateAsync(member, new() { Name = "a", ExpiresInDays = 1 })).Created!.Token;
        var tokens = _seed.Tokens(member, clock: _clock);

        (await tokens.FindAsync(token)).Should().NotBeNull();
        _clock.Advance(TimeSpan.FromDays(1));
        (await tokens.FindAsync(token)).Should().BeNull();
        (await tokens.ListOwnAsync()).Single().IsExpired.Should().BeTrue();
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(366, false)]
    [InlineData(30, true)]
    public async Task An_expiry_that_makes_no_sense_is_refused(int days, bool never)
    {
        var member = await _seed.HouseholdAsync();

        (await CreateAsync(member, new() { Name = "a", ExpiresInDays = days, NeverExpires = never }))
            .Result.Should().Be(McpTokenCreationResult.InvalidExpiry);
    }

    [Fact]
    public async Task A_token_needs_a_name()
    {
        (await CreateAsync(await _seed.HouseholdAsync(), new() { Name = " \u200b " }))
            .Result.Should().Be(McpTokenCreationResult.NameRequired);
    }

    [Fact]
    public async Task A_viewer_can_create_a_token_that_reads_but_not_one_that_writes()
    {
        var viewer = await _seed.HouseholdAsync(role: Role.Viewer);

        (await CreateAsync(viewer, new() { Name = "a", AllowWrite = true })).Result.Should().Be(McpTokenCreationResult.WriteNotAllowed);
        (await CreateAsync(viewer, new() { Name = "a" })).Result.Should().Be(McpTokenCreationResult.Created);
    }

    [Fact]
    public async Task A_household_without_the_plan_cannot_create_one()
    {
        var member = await _seed.HouseholdAsync(tenant: t => t.SubscriptionTier = SubscriptionTier.Organize);

        (await CreateAsync(member, new() { Name = "a" })).Result.Should().Be(McpTokenCreationResult.PlanNotIncluded);
    }

    [Fact]
    public async Task A_member_holds_only_so_many_and_revoking_one_makes_room()
    {
        var member = await _seed.HouseholdAsync();
        var first = await _seed.TokenAsync(member);
        for (var i = 1; i < McpAccessTokenService.MaxTokensPerMember; i++)
        {
            await _seed.TokenAsync(member);
        }

        (await CreateAsync(member, new() { Name = "one more" })).Result.Should().Be(McpTokenCreationResult.TooManyTokens);
        (await _seed.Tokens(member).RevokeAsync(first.Details.Id, anyMember: false)).Should().BeTrue();
        (await CreateAsync(member, new() { Name = "one more" })).Result.Should().Be(McpTokenCreationResult.Created);
    }

    [Fact]
    public async Task Members_see_and_revoke_their_own_and_admins_everyones_in_the_household()
    {
        var member = await _seed.HouseholdAsync();
        var admin = await _seed.MemberAsync(member.TenantId, Role.Admin);
        var outsider = await _seed.HouseholdAsync(role: Role.Admin);
        var token = await _seed.TokenAsync(member);

        (await _seed.Tokens(admin).ListOwnAsync()).Should().BeEmpty();
        (await _seed.Tokens(admin).ListHouseholdAsync()).Should().ContainSingle(t => t.Id == token.Details.Id);
        (await _seed.Tokens(outsider).ListHouseholdAsync()).Should().BeEmpty();

        (await _seed.Tokens(admin).RevokeAsync(token.Details.Id, anyMember: false)).Should().BeFalse();
        (await _seed.Tokens(outsider).RevokeAsync(token.Details.Id, anyMember: true)).Should().BeFalse();
        (await _seed.Tokens(member).FindAsync(token.Token)).Should().NotBeNull();

        (await _seed.Tokens(admin).RevokeAsync(token.Details.Id, anyMember: true)).Should().BeTrue();
        (await _seed.Tokens(member).FindAsync(token.Token)).Should().BeNull();
        (await _seed.Tokens(member).ListOwnAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(Role.Viewer, true)]
    [InlineData(Role.Editor, false)]
    public async Task The_list_says_when_a_token_cannot_make_changes_because_of_the_members_role(Role role, bool blocked)
    {
        var member = await _seed.HouseholdAsync();
        await _seed.TokenAsync(member, allowWrite: true);
        await _seed.ChangeAsync(db => db.UserRoles.IgnoreQueryFilters().Where(r => r.UserId == member.UserId)
            .ExecuteUpdateAsync(r => r.SetProperty(x => x.Role, role)));

        (await _seed.Tokens(member).ListOwnAsync()).Should().ContainSingle(t => t.AllowWrite && t.WriteBlockedByRole == blocked);
    }

    [Fact]
    public async Task Changes_are_listed_newest_first_by_what_they_changed_for_the_member_and_admins()
    {
        var member = await _seed.HouseholdAsync();
        var admin = await _seed.MemberAsync(member.TenantId, Role.Admin);
        var outsider = await _seed.HouseholdAsync(role: Role.Admin);
        var used = (await _seed.TokenAsync(member, allowWrite: true)).Details.Id;
        var other = (await _seed.TokenAsync(member, allowWrite: true)).Details.Id;
        var todo = new TodoItem
        {
            Id = Guid.NewGuid(), TenantId = member.TenantId, TaskType = TaskType.Other, DateEntered = DateTime.UtcNow, Reason = "", Description = "Fix the gate"
        };
        // As the app adds one for a product to review: only a reason
        var review = new TodoItem
        {
            Id = Guid.NewGuid(), TenantId = member.TenantId, TaskType = TaskType.Other, DateEntered = DateTime.UtcNow, Reason = "Review product: Tea"
        };
        // Another household's record is never named, whatever a change points at
        var theirs = new TodoItem
        {
            Id = Guid.NewGuid(), TenantId = outsider.TenantId, TaskType = TaskType.Other, DateEntered = DateTime.UtcNow, Reason = "", Description = "Secret"
        };
        Guid milk = default;
        await _seed.ChangeAsync(async db =>
        {
            milk = new Shelf(db, member.TenantId).Product("Milk").Id;
            var type = new MealType { Id = Guid.NewGuid(), TenantId = member.TenantId, Name = "Dinner" };
            var plan = new MealPlan { Id = Guid.NewGuid(), TenantId = member.TenantId, WeekStartDate = new DateOnly(2026, 12, 28) };
            var dinner = new MealPlanEntry { Id = Guid.NewGuid(), MealPlan = plan, MealType = type, InlineNote = "Leftovers" };
            var list = await db.ShoppingLists.FirstAsync(l => l.TenantId == member.TenantId);
            var item = new ShoppingListItem { Id = Guid.NewGuid(), TenantId = member.TenantId, ShoppingListId = list.Id, ProductId = milk, Amount = 1 };
            var chore = new Chore { Id = Guid.NewGuid(), TenantId = member.TenantId, Name = "Vacuum", PeriodType = "manually" };
            var party = new CalendarEvent
            {
                Id = Guid.NewGuid(), TenantId = member.TenantId, Title = "Party", CreatedByUserId = member.UserId,
                StartTimeUtc = DateTime.UtcNow, EndTimeUtc = DateTime.UtcNow.AddHours(1)
            };
            db.AddRange(todo, review, theirs, type, plan, dinner, item, chore, party);
            // Saving stamps the time, so it's set afterwards
            McpChange[] changes =
            [
                Change("create_calendar_event", nameof(CalendarEvent), party.Id, 1),
                Change("complete_chore", nameof(Chore), chore.Id, 2),
                Change("add_to_shopping_list", nameof(ShoppingListItem), item.Id, 3),
                Change("add_meal_to_plan", nameof(MealPlanEntry), dinner.Id, 4),
                Change("add_stock", nameof(Product), milk, 5),
                Change("add_todo", nameof(TodoItem), todo.Id, 6),
                Change("add_todo", nameof(TodoItem), Guid.NewGuid(), 7),
                Change("add_todo", nameof(TodoItem), theirs.Id, 8),
                Change("complete_todo", nameof(TodoItem), review.Id, 9)
            ];
            var times = changes.ToDictionary(c => c.Id, c => c.CreatedAt);
            db.AddRange(changes);
            await db.SaveChangesAsync();
            foreach (var (id, at) in times)
            {
                await db.McpChanges.IgnoreQueryFilters().Where(c => c.Id == id)
                    .ExecuteUpdateAsync(u => u.SetProperty(c => c.CreatedAt, at));
            }
        });

        var changes = await _seed.Tokens(member).ListChangesAsync(used, anyMember: false);
        changes!.Select(c => (c.Tool, c.RecordName)).Should().Equal(
            ("create_calendar_event", "Party"), ("complete_chore", "Vacuum"), ("add_to_shopping_list", "Milk"),
            ("add_meal_to_plan", "Leftovers"), ("add_stock", "Milk"), ("add_todo", "Fix the gate"), ("add_todo", null), ("add_todo", null),
            ("complete_todo", "Review product: Tea"));
        (await _seed.Tokens(member).ListChangesAsync(other, anyMember: false)).Should().BeEmpty();

        (await _seed.Tokens(admin).ListChangesAsync(used, anyMember: true)).Should().HaveCount(9);
        (await _seed.Tokens(admin).ListChangesAsync(used, anyMember: false)).Should().BeNull();
        (await _seed.Tokens(outsider).ListChangesAsync(used, anyMember: true)).Should().BeNull();
        await _seed.Tokens(member).RevokeAsync(used, anyMember: false);
        (await _seed.Tokens(member).ListChangesAsync(used, anyMember: false)).Should().BeNull();

        McpChange Change(string tool, string recordType, Guid recordId, int minutesAgo) => new()
        {
            Id = Guid.NewGuid(), TenantId = member.TenantId, UserId = member.UserId, CredentialId = used, Tool = tool,
            RecordType = recordType, RecordId = recordId, CreatedAt = DateTime.UtcNow.AddMinutes(-minutesAgo)
        };
    }

    [Theory]
    [InlineData(1)]
    [InlineData(0)] // The same second, so it could have ended after the session began
    public async Task A_session_that_has_ended_leaves_no_token_behind(int endedAfter)
    {
        // The session was good when the request arrived and ended before the token was saved, too
        // late for the revocation that goes with it
        var member = await _seed.HouseholdAsync();
        var issuedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 60;
        await _seed.ChangeAsync(db =>
        {
            db.UserJwtMinIats.Add(new UserJwtMinIat { UserId = member.UserId, MinIat = issuedAt + endedAfter });
            return Task.CompletedTask;
        });

        var creation = await _seed.Tokens(member).CreateAsync(new() { Name = "a" }, issuedAt);

        creation.Should().Be(new McpTokenCreation(McpTokenCreationResult.NotAllowed));
        await using var db = _seed.Context();
        (await db.McpAccessTokens.AnyAsync(t => t.UserId == member.UserId && t.RevokedAt == null)).Should().BeFalse();
        (await _seed.Tokens(member).CreateAsync(new() { Name = "a" }, issuedAt + endedAfter + 1)).Result
            .Should().Be(McpTokenCreationResult.Created, "a session signed in since is fine");
    }

    [Fact]
    public async Task Without_an_issue_time_a_session_ended_this_second_is_refused()
    {
        var member = await _seed.HouseholdAsync();
        await _seed.ChangeAsync(db =>
        {
            db.UserJwtMinIats.Add(new UserJwtMinIat { UserId = member.UserId, MinIat = _clock.GetUtcNow().ToUnixTimeSeconds() });
            return Task.CompletedTask;
        });

        (await CreateAsync(member, new() { Name = "a" })).Result.Should().Be(McpTokenCreationResult.NotAllowed);
        _clock.Advance(TimeSpan.FromSeconds(1));
        (await CreateAsync(member, new() { Name = "a" })).Result.Should().Be(McpTokenCreationResult.Created);
    }

    [Fact]
    public async Task Ending_every_token_gets_through_when_one_disappears_meanwhile()
    {
        var member = await _seed.HouseholdAsync();
        var gone = await _seed.TokenAsync(member);
        var other = await _seed.TokenAsync(member);
        await using var db = _seed.Context();
        await McpAccessTokenService.RevokeAllForUserAsync(db, member.UserId, CancellationToken.None);
        await _seed.ChangeAsync(async d => d.Remove(await d.McpAccessTokens.SingleAsync(t => t.Id == gone.Details.Id)));

        await McpAccessTokenService.SweepAllForUserAsync(db, member.UserId, CancellationToken.None);

        (await _seed.Tokens(member).FindAsync(other.Token)).Should().BeNull();
    }

    [Fact]
    public async Task Last_use_is_recorded_every_few_minutes()
    {
        var member = await _seed.HouseholdAsync();
        var token = (await CreateAsync(member, new() { Name = "a" })).Created!.Token;
        var first = _clock.GetUtcNow().UtcDateTime;

        await UseAsync(member, token);
        _clock.Advance(TimeSpan.FromMinutes(4));
        await UseAsync(member, token);
        (await _seed.Tokens(member).ListOwnAsync()).Single().LastUsedAt.Should().BeCloseTo(first, TimeSpan.FromSeconds(1));

        _clock.Advance(TimeSpan.FromMinutes(1));
        await UseAsync(member, token);
        (await _seed.Tokens(member).ListOwnAsync()).Single().LastUsedAt.Should().BeCloseTo(first.AddMinutes(5), TimeSpan.FromSeconds(1));
    }

    [Theory]
    [InlineData("")]
    [InlineData("fmcp_")]
    [InlineData("fmcp_short")]
    [InlineData("fhd_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("fmcp_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("fmcp_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA '")]
    public async Task Anything_else_is_not_a_token(string token)
    {
        (await _seed.Tokens(await _seed.HouseholdAsync()).FindAsync(token)).Should().BeNull();
    }

    private Task<McpTokenCreation> CreateAsync(Member member, CreateMcpAccessTokenRequest request) =>
        _seed.Tokens(member, clock: _clock).CreateAsync(request, sessionIssuedAt: null);

    private async Task UseAsync(Member member, string token)
    {
        var tokens = _seed.Tokens(member, clock: _clock);
        await tokens.RecordUseAsync((await tokens.FindAsync(token))!);
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }
}
