using System.Reflection;
using System.Text.Json;
using Famick.HomeManagement.Core.DTOs.Chores;
using Famick.HomeManagement.Core.DTOs.Tenant;
using Famick.HomeManagement.UI.Localization;
using Famick.HomeManagement.UI.Pages.Chores;
using Famick.HomeManagement.UI.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Moq;
using MudBlazor;

namespace Famick.HomeManagement.Tests.Unit.Pages;

/// <summary>
/// The web chore form keeps a chore saveable and its assignees labelled when what it refers to
/// has gone: a deleted product, or a member who is no longer active. Its members and Take turns
/// switch save as unassigned, one member's, shared or taking turns.
/// </summary>
public class ChoreDetailTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private static readonly Guid Alice = Guid.NewGuid();
    private static readonly Guid Dave = Guid.NewGuid();

    private readonly Mock<IApiClient> _api = new();
    private readonly ChoreDetail _page = new();

    public ChoreDetailTests()
    {
        var localizer = new Mock<ILocalizer>();
        localizer.Setup(l => l[It.IsAny<string>()]).Returns((string key) => key);
        localizer.Setup(l => l["chores.formerMemberNamed", It.IsAny<object[]>()])
            .Returns((string _, object[] args) => $"{args[0]} (former member)");

        Inject("ApiClient", _api.Object);
        Inject("L", localizer.Object);
        Inject("Snackbar", Mock.Of<ISnackbar>());
        Inject("DialogService", Mock.Of<IDialogService>());
        Inject("Navigation", new TestNavigationManager());

        _api.Setup(a => a.GetAsync<List<ChoreDetail.MemberItem>>("api/v1/calendar/members"))
            .ReturnsAsync(ApiResult<List<ChoreDetail.MemberItem>>.Success([new() { Id = Alice, DisplayName = "Alice" }]));
        _api.Setup(a => a.GetAsync<TenantDto>("api/v1/tenant"))
            .ReturnsAsync(ApiResult<TenantDto>.Success(new TenantDto { TimeZoneId = "America/New_York" }));
        _api.Setup(a => a.GetAsync<List<ChoreLogDto>>(It.IsAny<string>()))
            .ReturnsAsync(ApiResult<List<ChoreLogDto>>.Success([]));
    }

    private void Inject(string name, object value) =>
        typeof(ChoreDetail).GetProperty(name, Private)!.SetValue(_page, value);

    private T Get<T>(string field) => (T)typeof(ChoreDetail).GetField(field, Private)!.GetValue(_page)!;

    private async Task LoadAsync(ChoreDto chore)
    {
        _page.Id = chore.Id;
        _api.Setup(a => a.GetAsync<ChoreDto>($"api/v1/chores/{chore.Id}")).ReturnsAsync(ApiResult<ChoreDto>.Success(chore));
        await (Task)typeof(ChoreDetail).GetMethod("LoadDataAsync", Private)!.Invoke(_page, null)!;
    }

    [Fact]
    public async Task A_chore_whose_product_was_deleted_saves_without_consuming_it()
    {
        await LoadAsync(new ChoreDto
        {
            Id = Guid.NewGuid(), Name = "Descale kettle", PeriodType = "monthly", PeriodDays = 1,
            ConsumeProductOnExecution = true, ProductId = null, ProductAmount = 1
        });

        var model = Get<CreateChoreRequest>("_model");
        model.ConsumeProductOnExecution.Should().BeFalse();
        model.ProductAmount.Should().BeNull();
        new Core.Validators.Chores.CreateChoreRequestValidator().Validate(model).IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task A_chore_whose_product_still_exists_keeps_consuming_it()
    {
        var productId = Guid.NewGuid();
        await LoadAsync(new ChoreDto
        {
            Id = Guid.NewGuid(), Name = "Descale kettle", PeriodType = "monthly", PeriodDays = 1,
            ConsumeProductOnExecution = true, ProductId = productId, ProductAmount = 1
        });

        var model = Get<CreateChoreRequest>("_model");
        model.ConsumeProductOnExecution.Should().BeTrue();
        model.ProductId.Should().Be(productId);
        model.ProductAmount.Should().Be(1);
    }

    [Fact]
    public async Task A_rotation_member_who_is_no_longer_active_is_labelled_and_kept()
    {
        await LoadAsync(new ChoreDto
        {
            Id = Guid.NewGuid(), Name = "Dishes", PeriodType = "daily",
            AssignmentType = "round-robin", AssignmentConfig = JsonSerializer.Serialize(new[] { Alice, Dave })
        });

        Get<IReadOnlyCollection<Guid>>("_selectedUserIds").Should().Equal(Alice, Dave);
        Get<List<ChoreDetail.MemberItem>>("_users").Should().ContainSingle(u => u.Id == Dave)
            .Which.DisplayName.Should().Be("chores.formerMember");
    }

    [Fact]
    public async Task A_specific_assignee_who_is_no_longer_active_is_labelled_and_kept()
    {
        await LoadAsync(new ChoreDto
        {
            Id = Guid.NewGuid(), Name = "Mow", PeriodType = "weekly",
            AssignmentType = "specific-user", AssignmentConfig = Dave.ToString()
        });

        Get<IReadOnlyCollection<Guid>>("_selectedUserIds").Should().Equal(Dave);
        Get<List<ChoreDetail.MemberItem>>("_users").Should().ContainSingle(u => u.Id == Dave)
            .Which.DisplayName.Should().Be("chores.formerMember");
        Get<List<ChoreDetail.MemberItem>>("_users").Should().ContainSingle(u => u.Id == Alice)
            .Which.DisplayName.Should().Be("Alice");
    }

    [Fact]
    public async Task Inactive_assignees_are_labelled_with_their_own_names()
    {
        var erin = Guid.NewGuid();
        var deleted = Guid.NewGuid();
        await LoadAsync(new ChoreDto
        {
            Id = Guid.NewGuid(), Name = "Dishes", PeriodType = "daily",
            AssignmentType = "round-robin", AssignmentConfig = JsonSerializer.Serialize(new[] { Alice, Dave, erin, deleted }),
            ReferencedUsers =
            [
                new ChoreUserDto { UserId = Alice, DisplayName = "Alice" },
                new ChoreUserDto { UserId = Dave, DisplayName = "Dave Jones" },
                new ChoreUserDto { UserId = erin, DisplayName = "Erin Brown" },
            ]
        });

        var users = Get<List<ChoreDetail.MemberItem>>("_users");
        users.Single(u => u.Id == Alice).DisplayName.Should().Be("Alice");
        users.Single(u => u.Id == Dave).DisplayName.Should().Be("Dave Jones (former member)");
        users.Single(u => u.Id == erin).DisplayName.Should().Be("Erin Brown (former member)");
        users.Single(u => u.Id == deleted).DisplayName.Should().Be("chores.formerMember");
    }

    [Fact]
    public async Task A_rotating_chore_opens_with_take_turns_on()
    {
        await LoadAsync(new ChoreDto
        {
            Id = Guid.NewGuid(), Name = "Dishes", PeriodType = "daily",
            AssignmentType = "round-robin", AssignmentConfig = JsonSerializer.Serialize(new[] { Alice, Dave })
        });

        Get<IReadOnlyCollection<Guid>>("_selectedUserIds").Should().Equal(Alice, Dave);
        Get<bool>("_takeTurns").Should().BeTrue();
    }

    [Fact]
    public async Task A_shared_chore_opens_with_its_members_and_take_turns_off()
    {
        await LoadAsync(new ChoreDto
        {
            Id = Guid.NewGuid(), Name = "Dishes", PeriodType = "daily",
            AssignmentType = "shared", AssignmentConfig = $"{Dave},{Alice}"
        });

        Get<IReadOnlyCollection<Guid>>("_selectedUserIds").Should().Equal(Dave, Alice);
        Get<bool>("_takeTurns").Should().BeFalse();
    }

    [Fact]
    public void A_new_chore_starts_with_take_turns_off()
    {
        Get<bool>("_takeTurns").Should().BeFalse();
        Get<IReadOnlyCollection<Guid>>("_selectedUserIds").Should().BeEmpty();
    }

    [Fact]
    public void No_member_picked_saves_an_unassigned_chore()
    {
        ChoreDetail.BuildAssignment([], takeTurns: true).Should().Be(((string?)null, (string?)null));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void One_member_picked_saves_a_chore_assigned_to_them(bool takeTurns)
    {
        ChoreDetail.BuildAssignment([Alice], takeTurns).Should().Be(("specific-user", Alice.ToString()));
    }

    [Theory]
    [InlineData(false, "shared")]
    [InlineData(true, "round-robin")]
    public void Several_members_picked_share_it_or_take_turns(bool takeTurns, string type)
    {
        var (savedType, config) = ChoreDetail.BuildAssignment([Dave, Alice], takeTurns);

        savedType.Should().Be(type);
        config.Should().Be(JsonSerializer.Serialize(new[] { Dave, Alice }));
        new Core.Validators.Chores.CreateChoreRequestValidator()
            .Validate(new CreateChoreRequest { Name = "Dishes", PeriodType = "daily", AssignmentType = savedType, AssignmentConfig = config })
            .IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task A_shared_chore_names_its_members_where_it_shows_when_it_is_next_due()
    {
        await LoadAsync(new ChoreDto
        {
            Id = Guid.NewGuid(), Name = "Dishes", PeriodType = "daily",
            AssignmentType = "shared", AssignmentConfig = JsonSerializer.Serialize(new[] { Dave, Alice }),
            ReferencedUsers =
            [
                new ChoreUserDto { UserId = Alice, DisplayName = "Alice" },
                new ChoreUserDto { UserId = Dave, DisplayName = "Dave Jones" },
            ]
        });

        var names = (List<string>?)typeof(ChoreDetail).GetProperty("SharedMemberNames", Private)!.GetValue(_page);
        names.Should().Equal("Dave Jones", "Alice");
    }

    private static readonly TimeZoneInfo Chicago = TimeZoneInfo.FindSystemTimeZoneById("America/Chicago");

    [Fact]
    public void History_times_are_shown_in_local_time_not_UTC()
    {
        // 4 PM UTC is 10 AM in Chicago. The server's times are UTC, and come back without a kind
        // from some providers.
        var doneUtc = new DateTime(2026, 12, 27, 16, 0, 0, DateTimeKind.Utc);
        var tenInChicago = new DateTime(2026, 12, 27, 10, 0, 0).ToString("g");

        ChoreDetail.HistoryTime(new ChoreLogDto { TrackedTime = doneUtc }, Chicago).Should().Be(tenInChicago);
        ChoreDetail.HistoryTime(new ChoreLogDto { TrackedTime = DateTime.SpecifyKind(doneUtc, DateTimeKind.Unspecified) }, Chicago)
            .Should().Be(tenInChicago);
    }

    [Fact]
    public void A_history_entry_without_a_tracked_time_shows_when_it_was_recorded_in_local_time()
    {
        var recordedUtc = new DateTime(2026, 12, 27, 16, 0, 0, DateTimeKind.Utc);

        ChoreDetail.HistoryTime(new ChoreLogDto { TrackedTime = null, CreatedAt = recordedUtc }, Chicago)
            .Should().Be(new DateTime(2026, 12, 27, 10, 0, 0).ToString("g"));
    }

    private sealed class TestNavigationManager : NavigationManager
    {
        public TestNavigationManager() => Initialize("https://example.test/", "https://example.test/");

        protected override void NavigateToCore(string uri, bool forceLoad) { }
    }
}
