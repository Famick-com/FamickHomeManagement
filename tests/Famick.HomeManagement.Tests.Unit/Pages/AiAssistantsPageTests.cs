using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using Famick.HomeManagement.Core.DTOs.Mcp;
using Famick.HomeManagement.Core.Platform;
using Famick.HomeManagement.UI.Components.Settings;
using Famick.HomeManagement.UI.Localization;
using Famick.HomeManagement.UI.Pages.Settings;
using Famick.HomeManagement.UI.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Moq;
using MudBlazor;

namespace Famick.HomeManagement.Tests.Unit.Pages;

/// <summary>
/// Settings → AI assistants: what each member sees and may connect, that access is ended once, and
/// that a token shown once isn't lost without a question.
/// </summary>
public class AiAssistantsPageTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private const string Endpoint = "api/v1/mcp-tokens";

    private readonly Mock<IApiClient> _api = new();
    private readonly Mock<IDialogService> _dialogs = new();
    private readonly AiAssistants _page = new();
    private readonly McpSetupDto _setup = new() { Enabled = true, PlanIncluded = true, MayAllowWrite = true };
    private readonly McpAccessTokenDto _token = new() { Id = Guid.NewGuid(), Name = "Laptop", AllowWrite = true };
    private readonly TestNavigationManager _navigation = new("http://famick.lan:8080/");

    public AiAssistantsPageTests()
    {
        _api.Setup(a => a.GetAsync<McpSetupDto>(AiAssistants.SetupEndpoint)).ReturnsAsync(ApiResult<McpSetupDto>.Success(_setup));
        _api.Setup(a => a.GetAsync<List<McpAccessTokenDto>>(It.IsAny<string>()))
            .ReturnsAsync(ApiResult<List<McpAccessTokenDto>>.Success([_token]));
    }

    private async Task OpenAsync(string role = "Editor", ServerPlatform platform = ServerPlatform.SelfHosted)
    {
        var platformState = new PlatformState(_api.Object);
        platformState.Set(platform);
        var user = new ClaimsPrincipal(new ClaimsIdentity([new("role", role), new("sub", Guid.NewGuid().ToString())], "test", "sub", "role"));
        var authentication = new Mock<AuthenticationStateProvider>();
        authentication.Setup(a => a.GetAuthenticationStateAsync()).ReturnsAsync(new AuthenticationState(user));
        Inject(_page, "ApiClient", _api.Object);
        Inject(_page, "Snackbar", Mock.Of<ISnackbar>());
        Inject(_page, "L", Mock.Of<ILocalizer>());
        Inject(_page, "DialogService", _dialogs.Object);
        Inject(_page, "Navigation", _navigation);
        Inject(_page, "PlatformState", platformState);
        Inject(_page, "Authentication", authentication.Object);
        await Call(_page, "OnInitializedAsync");
    }

    [Theory]
    [InlineData("Viewer", Endpoint)]
    [InlineData("Editor", Endpoint)]
    [InlineData("Admin", Endpoint + "/household")]
    public async Task Admins_see_everyones_and_other_members_their_own(string role, string endpoint)
    {
        await OpenAsync(role);

        _api.Verify(a => a.GetAsync<List<McpAccessTokenDto>>(endpoint), Times.Once);
        Field<List<McpAccessTokenDto>>(_page, "_items").Should().ContainSingle();
    }

    [Theory]
    [InlineData(ServerPlatform.SelfHosted, true, true)]
    [InlineData(ServerPlatform.Cloud, true, true)]
    [InlineData(ServerPlatform.Cloud, false, false)]
    [InlineData(ServerPlatform.HomeAssistant, true, false)]
    public async Task Connecting_is_offered_only_where_it_works(ServerPlatform platform, bool planIncluded, bool offered)
    {
        _setup.PlanIncluded = planIncluded;

        await OpenAsync(platform: platform);

        Property<bool>(_page, "CanConnect").Should().Be(offered);
    }

    [Theory]
    [InlineData(null, "http://famick.lan:8080/mcp")]
    [InlineData("https://home.example.com/mcp", "https://home.example.com/mcp")]
    public async Task The_address_is_the_public_one_or_else_the_one_in_use(string? publicAddress, string expected)
    {
        _setup.PublicAddress = publicAddress;

        await OpenAsync();

        Property<string>(_page, "Address").Should().Be(expected);
    }

    [Fact]
    public async Task With_assistants_switched_off_there_is_no_page()
    {
        _setup.Enabled = false;
        var notFound = false;
        _navigation.OnNotFound += (_, _) => notFound = true;

        await OpenAsync();

        notFound.Should().BeTrue();
        _api.Verify(a => a.GetAsync<List<McpAccessTokenDto>>(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task An_unreachable_server_shows_the_error_instead_of_loading_forever()
    {
        _api.Setup(a => a.GetAsync<List<McpAccessTokenDto>>(It.IsAny<string>())).ThrowsAsync(new HttpRequestException());

        await OpenAsync();

        Field<object>(_page, "_items").Should().BeNull();
        Field<bool>(_page, "_loading").Should().BeFalse();
    }

    [Fact]
    public async Task Access_is_ended_once_however_often_it_is_clicked_and_the_list_reloads()
    {
        await OpenAsync();
        _api.Setup(a => a.DeleteAsync($"{Endpoint}/{_token.Id}")).ReturnsAsync(ApiResult.Failure("Token not found", 404));
        var answer = new TaskCompletionSource<bool?>();
        Asked(_dialogs).Returns(answer.Task);

        var first = Call(_page, "RevokeAsync", _token);
        var second = Call(_page, "RevokeAsync", _token);
        answer.SetResult(true);
        await Task.WhenAll(first, second);

        _api.Verify(a => a.DeleteAsync(It.IsAny<string>()), Times.Once);
        _api.Verify(a => a.GetAsync<List<McpAccessTokenDto>>(Endpoint), Times.Exactly(2));
    }

    [Fact]
    public async Task Changes_that_arrive_after_another_row_was_opened_are_left_out()
    {
        await OpenAsync();
        var late = new TaskCompletionSource<ApiResult<List<McpChangeDto>>>();
        var other = new McpAccessTokenDto { Id = Guid.NewGuid() };
        _api.Setup(a => a.GetAsync<List<McpChangeDto>>($"{Endpoint}/{_token.Id}/changes")).Returns(late.Task);
        _api.Setup(a => a.GetAsync<List<McpChangeDto>>($"{Endpoint}/{other.Id}/changes"))
            .ReturnsAsync(ApiResult<List<McpChangeDto>>.Success([]));

        var first = Call(_page, "ToggleChangesAsync", _token);
        await Call(_page, "ToggleChangesAsync", other);
        late.SetResult(ApiResult<List<McpChangeDto>>.Success([new() { Tool = "add_todo" }]));
        await first;

        Field<List<McpChangeDto>>(_page, "_changes").Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, 0, true, null, true)]
    [InlineData(true, 30, true, 30, false)]
    [InlineData(false, 90, false, 90, false)]
    public async Task A_token_is_created_as_chosen_and_never_writes_for_a_viewer(
        bool mayAllowWrite, int days, bool allowWrite, int? expiresInDays, bool neverExpires)
    {
        CreateMcpAccessTokenRequest? sent = null;
        var dialog = Dialog(mayAllowWrite, r => sent = r);
        Set(dialog, "_name", " Laptop ");
        Set(dialog, "_days", days);
        Set(dialog, "_allowWrite", true);

        await Call(dialog, "CreateAsync");

        sent.Should().BeEquivalentTo(new CreateMcpAccessTokenRequest
        {
            Name = "Laptop", AllowWrite = allowWrite, ExpiresInDays = expiresInDays, NeverExpires = neverExpires
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Leaving_with_an_uncopied_token_asks_first(bool copied, bool closes)
    {
        var instance = new Mock<IMudDialogInstance>();
        var dialog = Dialog(mayAllowWrite: true, _ => { }, instance);
        Asked(_dialogs).ReturnsAsync((bool?)null);
        await Call(dialog, "CreateAsync");
        if (copied)
        {
            typeof(CreateAssistantTokenDialog).GetMethod("MarkCopied", Private)!.Invoke(dialog, null);
        }

        await Call(dialog, "Close");

        instance.Verify(d => d.Close(It.IsAny<DialogResult>()), closes ? Times.Once : Times.Never);
    }

    [Fact]
    public void The_settings_to_paste_carry_the_address_and_token()
    {
        AssistantSetup.ClaudeCodeCommand("https://h.example/mcp", "fmcp_x").Should().Be(
            "claude mcp add --transport http famick --scope user https://h.example/mcp --header \"Authorization: Bearer fmcp_x\"");

        var server = JsonDocument.Parse(AssistantSetup.JsonConfig("https://h.example/mcp", "fmcp_x")).RootElement
            .GetProperty("mcpServers").GetProperty("famick");
        server.GetProperty("url").GetString().Should().Be("https://h.example/mcp");
        server.GetProperty("headers").GetProperty("Authorization").GetString().Should().Be("Bearer fmcp_x");
    }

    [Fact]
    public void Every_message_the_page_can_show_exists()
    {
        var ui = Path.Combine(RepoRoot, "src", "Famick.HomeManagement.UI");
        var keys = new[]
            {
                "Pages/Settings/AiAssistants.razor", "Components/Settings/CreateAssistantTokenDialog.razor", "Components/Settings/CopyableText.razor"
            }
            .SelectMany(file => Regex.Matches(File.ReadAllText(Path.Combine(ui, file)), @"""(?<key>(assistants|common|connect|nav)\.[A-Za-z.]+)""")
                .Select(m => m.Groups["key"].Value))
            .Concat(AiAssistants.KnownTools.Select(tool => $"assistants.changes.tools.{tool}"))
            .Concat(new[] { "revoke", "disconnect" }.SelectMany(kind =>
                new[] { "title", "confirm", "action", "done" }.Select(part => $"assistants.{kind}.{part}")))
            .Distinct()
            .ToList();
        var locale = JsonDocument.Parse(File.ReadAllText(Path.Combine(ui, "wwwroot", "locales", "en.json"))).RootElement;

        keys.Should().Contain(["assistants.sharedWarning", "assistants.create.neverWarning"], "the scan has to find the keys to mean anything");
        keys.Where(key => !Exists(locale, key)).Should().BeEmpty("a missing key renders as its own name");
    }

    private static bool Exists(JsonElement root, string key)
    {
        foreach (var segment in key.Split('.'))
        {
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(segment, out root))
                return false;
        }
        return root.ValueKind == JsonValueKind.String;
    }

    [Fact]
    public void Every_tool_that_makes_changes_has_its_own_line()
    {
        var writeTools = typeof(Famick.HomeManagement.Mcp.StartupExtensions).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance))
            .Select(m => m.GetCustomAttribute<ModelContextProtocol.Server.McpServerToolAttribute>())
            .Where(tool => tool is { ReadOnly: false })
            .Select(tool => tool!.Name!)
            .ToList();
        using var locale = System.Text.Json.JsonDocument.Parse(File.ReadAllText(
            Path.Combine(RepoRoot, "src/Famick.HomeManagement.UI/wwwroot/locales/en.json")));
        var lines = locale.RootElement.GetProperty("assistants").GetProperty("changes").GetProperty("tools")
            .EnumerateObject().Select(line => line.Name);

        writeTools.Should().NotBeEmpty();
        AiAssistants.KnownTools.Should().BeEquivalentTo(writeTools);
        lines.Should().BeEquivalentTo([.. writeTools, "other"]);
    }

    private CreateAssistantTokenDialog Dialog(
        bool mayAllowWrite, Action<CreateMcpAccessTokenRequest> sent, Mock<IMudDialogInstance>? instance = null)
    {
        _api.Setup(a => a.PostAsync<CreateMcpAccessTokenRequest, CreatedMcpAccessTokenDto>(Endpoint, It.IsAny<CreateMcpAccessTokenRequest>()))
            .Callback<string, CreateMcpAccessTokenRequest>((_, request) => sent(request))
            .ReturnsAsync(ApiResult<CreatedMcpAccessTokenDto>.Success(new() { Token = "fmcp_x" }));
        var dialog = new CreateAssistantTokenDialog();
        typeof(CreateAssistantTokenDialog).GetProperty("MayAllowWrite")!.SetValue(dialog, mayAllowWrite);
        Inject(dialog, "ApiClient", _api.Object);
        Inject(dialog, "Dialogs", _dialogs.Object);
        Inject(dialog, "L", Mock.Of<ILocalizer>());
        Inject(dialog, "MudDialog", (instance ?? new Mock<IMudDialogInstance>()).Object);
        return dialog;
    }

    private static Moq.Language.Flow.ISetup<IDialogService, Task<bool?>> Asked(Mock<IDialogService> dialogs) =>
        dialogs.Setup(d => d.ShowMessageBoxAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DialogOptions>()));

    private static void Inject(object target, string name, object value) =>
        target.GetType().GetProperty(name, Private)!.SetValue(target, value);

    private static void Set(object target, string name, object value) =>
        target.GetType().GetField(name, Private)!.SetValue(target, value);

    private static T? Field<T>(object target, string name) => (T?)target.GetType().GetField(name, Private)!.GetValue(target);

    private static T? Property<T>(object target, string name) => (T?)target.GetType().GetProperty(name, Private)!.GetValue(target);

    private static Task Call(object target, string method, params object[] arguments) =>
        (Task)target.GetType().GetMethod(method, Private)!.Invoke(target, arguments)!;

    private static string RepoRoot
    {
        get
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Famick.sln")))
                directory = directory.Parent;
            return directory?.FullName ?? throw new InvalidOperationException("Could not locate the repository root.");
        }
    }

    private sealed class TestNavigationManager : NavigationManager
    {
        public TestNavigationManager(string baseUri) => Initialize(baseUri, baseUri);

        protected override void NavigateToCore(string uri, bool forceLoad) { }
    }
}
