using System.Reflection;
using Famick.HomeManagement.Core.DTOs.Chores;
using Famick.HomeManagement.Core.DTOs.Users;
using Famick.HomeManagement.UI.Localization;
using Famick.HomeManagement.UI.Pages.Chores;
using Famick.HomeManagement.UI.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Moq;
using MudBlazor;

namespace Famick.HomeManagement.Tests.Unit.Pages;

/// <summary>
/// The web chore list's My Chores shows the chores the signed-in member is next on, and each
/// shared chore they're one of the members of, matched by their id.
/// </summary>
public class ChoresPageTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private static readonly Guid Alice = Guid.NewGuid();
    private static readonly Guid Bob = Guid.NewGuid();

    private readonly Mock<IApiClient> _api = new();
    private readonly Chores _page = new();

    public ChoresPageTests()
    {
        var localizer = new Mock<ILocalizer>();
        localizer.Setup(l => l[It.IsAny<string>()]).Returns((string key) => key);

        Inject("ApiClient", _api.Object);
        Inject("L", localizer.Object);
        Inject("Snackbar", Mock.Of<ISnackbar>());
        Inject("Navigation", new TestNavigationManager());
    }

    private void Inject(string name, object value) =>
        typeof(Chores).GetProperty(name, Private)!.SetValue(_page, value);

    private static ChoreSummaryDto Shared(string name, params Guid[] members) => new()
    {
        Id = Guid.NewGuid(), Name = name, PeriodType = "daily",
        AssignmentType = "shared", AssignedUserIds = [.. members], AssignedUserNames = ["Alice", "Bob"]
    };

    private static ChoreSummaryDto Next(string name, string type, Guid? next) => new()
    {
        Id = Guid.NewGuid(), Name = name, PeriodType = "daily",
        AssignmentType = type, NextExecutionAssignedToUserId = next,
        AssignedUserIds = type == "round-robin" ? [Alice, Bob] : [],
        AssignedToUserName = next is null ? null : "Someone"
    };

    private async Task<List<string>> MyChoresAsync(Guid signedIn, params ChoreSummaryDto[] chores)
    {
        _api.Setup(a => a.GetAsync<ManagedUserDto>("api/v1/users/me"))
            .ReturnsAsync(ApiResult<ManagedUserDto>.Success(new ManagedUserDto { Id = signedIn }));
        _api.Setup(a => a.GetAsync<List<ChoreSummaryDto>>("api/v1/chores"))
            .ReturnsAsync(ApiResult<List<ChoreSummaryDto>>.Success([.. chores]));
        await (Task)typeof(Chores).GetMethod("OnInitializedAsync", Private)!.Invoke(_page, null)!;

        typeof(Chores).GetField("_myChoresOnly", Private)!.SetValue(_page, true);
        var filtered = (List<ChoreSummaryDto>)typeof(Chores).GetProperty("_filteredChores", Private)!.GetValue(_page)!;
        return filtered.Select(c => c.Name).ToList();
    }

    [Fact]
    public async Task My_chores_includes_a_shared_chore_for_each_of_its_members()
    {
        var chores = new[] { Shared("Dishes", Alice, Bob) };

        (await MyChoresAsync(Alice, chores)).Should().Equal("Dishes");
        (await MyChoresAsync(Bob, chores)).Should().Equal("Dishes");
        (await MyChoresAsync(Guid.NewGuid(), chores)).Should().BeEmpty();
    }

    [Fact]
    public async Task My_chores_includes_a_rotation_only_for_whoever_is_next()
    {
        var chores = new[] { Next("Bins", "round-robin", Bob) };

        (await MyChoresAsync(Bob, chores)).Should().Equal("Bins");
        (await MyChoresAsync(Alice, chores)).Should().BeEmpty("being in the rotation isn't having the turn");
    }

    [Fact]
    public async Task My_chores_matches_by_id_not_by_name()
    {
        var chores = new[]
        {
            Next("Mow", "specific-user", Alice),
            Next("Sweep", null!, null),
            Shared("Dishes", Bob),
        };

        (await MyChoresAsync(Alice, chores)).Should().Equal("Mow");
    }

    [Fact]
    public async Task My_chores_shows_nothing_when_the_signed_in_member_cannot_be_read()
    {
        _api.Setup(a => a.GetAsync<ManagedUserDto>("api/v1/users/me"))
            .ReturnsAsync(ApiResult<ManagedUserDto>.Failure("unavailable"));
        _api.Setup(a => a.GetAsync<List<ChoreSummaryDto>>("api/v1/chores"))
            .ReturnsAsync(ApiResult<List<ChoreSummaryDto>>.Success([Shared("Dishes", Alice), Next("Mow", "specific-user", Alice)]));
        await (Task)typeof(Chores).GetMethod("OnInitializedAsync", Private)!.Invoke(_page, null)!;
        typeof(Chores).GetField("_myChoresOnly", Private)!.SetValue(_page, true);

        ((List<ChoreSummaryDto>)typeof(Chores).GetProperty("_filteredChores", Private)!.GetValue(_page)!)
            .Should().BeEmpty();
    }

    private sealed class TestNavigationManager : NavigationManager
    {
        public TestNavigationManager() => Initialize("https://example.test/", "https://example.test/");

        protected override void NavigateToCore(string uri, bool forceLoad) { }
    }
}
