using System.Reflection;
using Famick.HomeManagement.Core.DTOs.ExternalAuth;
using Famick.HomeManagement.Shared.Net;
using Famick.HomeManagement.UI.Pages.Authentication;
using Famick.HomeManagement.UI.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;
using Moq;

namespace Famick.HomeManagement.Tests.Unit.Services;

/// <summary>
/// The page a visitor was headed for survives each way of signing in, and the address a provider is
/// given stays the registered one whatever that page is.
/// </summary>
public class SignInReturnTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private const string Here = "/connect?request=aB3-_x";

    private static readonly RedirectUrlValidator Validator = new(Options.Create(new RedirectUriAllowListOptions()));

    [Fact]
    public async Task The_provider_gets_the_registered_address_and_the_tab_keeps_the_page()
    {
        var storage = new TabStorage();
        var api = new Mock<IApiClient>();
        string? asked = null;
        api.Setup(a => a.GetAsync<ExternalAuthChallengeResponse>(It.IsAny<string>()))
            .Callback<string>(endpoint => asked = endpoint)
            .ReturnsAsync(ApiResult<ExternalAuthChallengeResponse>.Success(
                new ExternalAuthChallengeResponse { AuthorizationUrl = "https://provider.example/auth", State = "state-1" }));
        var page = new Login { ReturnUrl = Here };
        Inject(page, "ApiClient", api.Object);
        Inject(page, "Navigation", new Browser());
        Inject(page, "JSRuntime", storage);
        Inject(page, "RedirectValidator", Validator);

        await (Task)typeof(Login).GetMethod("InitiateExternalLoginAsync", Private)!.Invoke(page, ["Google"])!;

        asked.Should().EndWith(Uri.EscapeDataString("https://home.example.com/auth/external/callback/google?returnUrl=%2F"));
        (await SignInReturn.TakeAsync(storage, "state-1")).Should().Be(Here);
    }

    [Fact]
    public async Task A_kept_page_is_for_its_own_sign_in_and_used_once()
    {
        var storage = new TabStorage();
        await SignInReturn.KeepAsync(storage, "state-1", Here);

        (await SignInReturn.TakeAsync(storage, "state-2")).Should().BeNull();
        (await SignInReturn.TakeAsync(storage, "state-1")).Should().Be(Here);
        (await SignInReturn.TakeAsync(storage, "state-1")).Should().BeNull();
    }

    [Fact]
    public async Task A_browser_without_storage_still_signs_in()
    {
        var blocked = new Mock<IJSRuntime>();
        blocked.Setup(j => j.InvokeAsync<string?>(It.IsAny<string>(), It.IsAny<object?[]?>())).Throws(new JSException("denied"));

        (await SignInReturn.TakeAsync(blocked.Object, "state-1")).Should().BeNull();
    }

    [Theory]
    [InlineData(Here, "/accept-terms?returnUrl=%2Fconnect%3Frequest%3DaB3-_x")]
    [InlineData("/", "/accept-terms")]
    public void A_page_in_between_carries_it_on(string returnUrl, string expected)
    {
        SignInReturn.Via("/accept-terms", returnUrl).Should().Be(expected);
    }

    [Theory]
    [InlineData("connect?request=aB3-_x", "accept-terms?returnUrl=%2Fconnect%3Frequest%3DaB3-_x")]
    [InlineData("force-change-password?returnUrl=%2Fconnect%3Frequest%3DaB3-_x", "accept-terms?returnUrl=%2Fconnect%3Frequest%3DaB3-_x")]
    [InlineData("login", "accept-terms")]
    [InlineData("", "accept-terms")]
    [InlineData("accept-terms?returnUrl=%2Fconnect", null)]
    public void Terms_that_come_due_while_signed_in_bring_the_member_back(string here, string? goesTo)
    {
        var browser = new Browser(here);

        SignInReturn.Interrupt(browser, "/accept-terms");

        browser.Went.Should().Be(goesTo);
    }

    [Theory]
    [InlineData(Here, Here)]
    [InlineData(null, "/")]
    [InlineData("//evil.example/x", "/")]
    [InlineData("https://evil.example/x", "/")]
    public void Only_a_page_in_the_app_is_returned_to(string? returnUrl, string expected)
    {
        SignInReturn.Safe(Validator, returnUrl).Should().Be(expected);
    }

    private static void Inject(object page, string name, object value) =>
        page.GetType().GetProperty(name, Private)!.SetValue(page, value);

    private sealed class Browser : NavigationManager
    {
        public Browser(string page = "login") =>
            Initialize("https://home.example.com/", $"https://home.example.com/{page}");

        public string? Went { get; private set; }

        protected override void NavigateToCore(string uri, NavigationOptions options) => Went = uri;
    }

    private sealed class TabStorage : IJSRuntime
    {
        private readonly Dictionary<string, object?> _items = [];

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            var key = (string)args![0]!;
            object? result = null;
            switch (identifier)
            {
                case "sessionStorage.setItem": _items[key] = args[1]; break;
                case "sessionStorage.getItem": result = _items.GetValueOrDefault(key); break;
                case "sessionStorage.removeItem": _items.Remove(key); break;
                default: throw new InvalidOperationException(identifier);
            }
            return ValueTask.FromResult((TValue)result!);
        }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            InvokeAsync<TValue>(identifier, args);
    }
}
