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
/// has gone: a deleted product, or a member who is no longer active.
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

        Get<Guid?>("_specificUserId").Should().Be(Dave);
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

    private sealed class TestNavigationManager : NavigationManager
    {
        public TestNavigationManager() => Initialize("https://example.test/", "https://example.test/");

        protected override void NavigateToCore(string uri, bool forceLoad) { }
    }
}
