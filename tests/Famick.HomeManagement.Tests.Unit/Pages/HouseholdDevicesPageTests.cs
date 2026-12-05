using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Famick.HomeManagement.Core.DTOs.Devices;
using Famick.HomeManagement.UI.Components.Common;
using Famick.HomeManagement.UI.Localization;
using Famick.HomeManagement.UI.Pages.Settings;
using Famick.HomeManagement.UI.Services;
using FluentAssertions;
using Moq;
using MudBlazor;

namespace Famick.HomeManagement.Tests.Unit.Pages;

/// <summary>
/// Settings → Devices: a device is revoked or renamed once, however quickly the button is clicked
/// again, and the list catches up with what the server holds.
/// </summary>
public class HouseholdDevicesPageTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private const string Endpoint = "api/v1/devices";

    private readonly Mock<IApiClient> _api = new();
    private readonly Mock<IDialogService> _dialogs = new();
    private readonly HouseholdDevices _page = new();
    private readonly HouseholdDeviceDto _device = new() { Id = Guid.NewGuid(), Name = "Living room" };

    public HouseholdDevicesPageTests()
    {
        Inject("ApiClient", _api.Object);
        Inject("Snackbar", Mock.Of<ISnackbar>());
        Inject("L", Mock.Of<ILocalizer>());
        Inject("DialogService", _dialogs.Object);
        _api.Setup(a => a.GetAsync<List<HouseholdDeviceDto>>(Endpoint))
            .ReturnsAsync(ApiResult<List<HouseholdDeviceDto>>.Success([]));
    }

    private void Inject(string name, object value) =>
        typeof(HouseholdDevices).GetProperty(name, Private)!.SetValue(_page, value);

    private Task Call(string method, HouseholdDeviceDto device) =>
        (Task)typeof(HouseholdDevices).GetMethod(method, Private)!.Invoke(_page, [device])!;

    private Guid? Working => (Guid?)typeof(HouseholdDevices).GetField("_working", Private)!.GetValue(_page);

    private TaskCompletionSource<bool?> AskedToRevoke()
    {
        var answer = new TaskCompletionSource<bool?>();
        _dialogs.Setup(d => d.ShowMessageBoxAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DialogOptions>()))
            .Returns(answer.Task);
        return answer;
    }

    private void RenameAnswered(DialogResult result)
    {
        var dialog = new Mock<IDialogReference>();
        dialog.Setup(d => d.Result).ReturnsAsync(result);
        _dialogs.Setup(d => d.ShowAsync<InputDialog>(It.IsAny<string>(), It.IsAny<DialogParameters>(), It.IsAny<DialogOptions>()))
            .ReturnsAsync(dialog.Object);
    }

    [Fact]
    public async Task A_second_revoke_while_the_question_is_open_is_ignored()
    {
        _api.Setup(a => a.DeleteAsync($"{Endpoint}/{_device.Id}")).ReturnsAsync(ApiResult.Success());
        var answer = AskedToRevoke();

        var first = Call("RevokeAsync", _device);
        var second = Call("RevokeAsync", _device);
        answer.SetResult(true);
        await Task.WhenAll(first, second);

        _api.Verify(a => a.DeleteAsync(It.IsAny<string>()), Times.Once);
        Working.Should().BeNull();
    }

    [Fact]
    public async Task Cancelling_the_question_revokes_nothing()
    {
        AskedToRevoke().SetResult(false);

        await Call("RevokeAsync", _device);

        _api.Verify(a => a.DeleteAsync(It.IsAny<string>()), Times.Never);
        Working.Should().BeNull();
    }

    [Fact]
    public async Task A_device_already_gone_counts_as_revoked_and_the_list_reloads()
    {
        _api.Setup(a => a.DeleteAsync($"{Endpoint}/{_device.Id}")).ReturnsAsync(ApiResult.Failure("Device not found", 404));
        AskedToRevoke().SetResult(true);

        await Call("RevokeAsync", _device);

        _api.Verify(a => a.GetAsync<List<HouseholdDeviceDto>>(Endpoint), Times.Once);
    }

    [Fact]
    public async Task An_unreachable_server_shows_the_error_instead_of_loading_forever()
    {
        _api.Setup(a => a.GetAsync<List<HouseholdDeviceDto>>(Endpoint)).ThrowsAsync(new HttpRequestException());

        await (Task)typeof(HouseholdDevices).GetMethod("LoadAsync", Private)!.Invoke(_page, null)!;

        typeof(HouseholdDevices).GetField("_devices", Private)!.GetValue(_page).Should().BeNull();
        ((bool)typeof(HouseholdDevices).GetField("_loading", Private)!.GetValue(_page)!).Should().BeFalse();
    }

    [Fact]
    public async Task A_revoke_that_cannot_reach_the_server_is_reported_not_thrown()
    {
        _api.Setup(a => a.DeleteAsync($"{Endpoint}/{_device.Id}")).ThrowsAsync(new HttpRequestException());
        AskedToRevoke().SetResult(true);

        await Call("RevokeAsync", _device);

        Working.Should().BeNull();
        _api.Verify(a => a.GetAsync<List<HouseholdDeviceDto>>(Endpoint), Times.Once);
    }

    [Fact]
    public async Task Rename_sends_the_new_name_trimmed()
    {
        RenameHouseholdDeviceRequest? sent = null;
        _api.Setup(a => a.PutAsync($"{Endpoint}/{_device.Id}", It.IsAny<RenameHouseholdDeviceRequest>()))
            .Callback<string, RenameHouseholdDeviceRequest>((_, request) => sent = request)
            .ReturnsAsync(ApiResult.Success());
        RenameAnswered(DialogResult.Ok("  Den TV  "));

        await Call("RenameAsync", _device);

        sent!.Name.Should().Be("Den TV");
        Working.Should().BeNull();
    }

    [Theory]
    [InlineData("Living room")]
    [InlineData("   ")]
    public async Task A_rename_to_the_same_name_or_nothing_sends_nothing(string name)
    {
        RenameAnswered(DialogResult.Ok(name));

        await Call("RenameAsync", _device);

        _api.Verify(a => a.PutAsync(It.IsAny<string>(), It.IsAny<RenameHouseholdDeviceRequest>()), Times.Never);
        Working.Should().BeNull();
    }

    [Fact]
    public async Task Cancelling_the_rename_sends_nothing()
    {
        RenameAnswered(DialogResult.Cancel());

        await Call("RenameAsync", _device);

        _api.Verify(a => a.PutAsync(It.IsAny<string>(), It.IsAny<RenameHouseholdDeviceRequest>()), Times.Never);
        Working.Should().BeNull();
    }

    [Fact]
    public void Every_message_the_device_pages_can_show_exists()
    {
        var pages = Path.Combine(RepoRoot, "src", "Famick.HomeManagement.UI", "Pages", "Settings");
        var keys = new[] { "LinkDevice.razor", "HouseholdDevices.razor", "Settings.razor" }
            .SelectMany(file => Regex.Matches(File.ReadAllText(Path.Combine(pages, file)), @"L\[""(?<key>[^""]+)""")
                .Select(m => m.Groups["key"].Value))
            .Distinct()
            .ToList();

        var locale = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(RepoRoot, "src", "Famick.HomeManagement.UI", "wwwroot", "locales", "en.json"))).RootElement;
        var missing = keys.Where(key => Resolve(locale, key) is not { ValueKind: JsonValueKind.String }).ToList();

        keys.Should().Contain("devices.link.warning", "the scan has to find the pages' keys to mean anything");
        missing.Should().BeEmpty("a missing key renders as its own name. Missing: {0}", string.Join(", ", missing));
    }

    private static JsonElement? Resolve(JsonElement root, string key)
    {
        var current = root;
        foreach (var segment in key.Split('.'))
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(segment, out var next))
                return null;
            current = next;
        }
        return current;
    }

    private static string RepoRoot
    {
        get
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Famick.sln")))
                directory = directory.Parent;
            return directory?.FullName
                ?? throw new InvalidOperationException("Could not locate the repository root from the test output directory.");
        }
    }
}
