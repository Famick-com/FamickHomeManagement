using System.Web;
using Famick.HomeManagement.Shared.Net;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace Famick.HomeManagement.UI.Services;

/// <summary>
/// Keeps the page a visitor was headed for while they sign in.
/// </summary>
/// <remarks>
/// A provider accepts only callback addresses registered with it, so the page can't travel in that
/// address. It waits in the browser tab instead, under the sign-in's own <c>state</c>.
/// </remarks>
public static class SignInReturn
{
    /// <summary>The callback address registered with the providers, the same for every sign-in.</summary>
    public static string CallbackPath(string provider) =>
        $"auth/external/callback/{provider.ToLowerInvariant()}?returnUrl=%2F";

    /// <summary>Adds where to go afterwards to a page that comes between signing in and the app.</summary>
    public static string Via(string path, string returnUrl) =>
        returnUrl == "/" ? path : $"{path}?returnUrl={Uri.EscapeDataString(returnUrl)}";

    /// <summary>
    /// Sends the visitor to a page they have to deal with first, and has it bring them back to where
    /// they are. Coming from one of the sign-in pages, it passes on the page that one was given.
    /// </summary>
    public static void Interrupt(NavigationManager navigation, string path)
    {
        var here = "/" + navigation.ToBaseRelativePath(navigation.Uri);
        var page = here.Split('?', '#')[0];
        if (page.Equals(path, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (SignInPages.Any(p => page.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
        {
            here = HttpUtility.ParseQueryString(new Uri(navigation.Uri).Query)["returnUrl"] is { Length: > 0 } given ? given : "/";
        }

        navigation.NavTo(Via(path, here));
    }

    private static readonly string[] SignInPages =
        ["/login", "/register", "/setup", "/auth/", "/accept-terms", "/force-change-password"];

    /// <summary>The page to go to, when it is one the app may return to, or <paramref name="otherwise"/>.</summary>
    public static string Safe(IRedirectUrlValidator validator, string? returnUrl, string otherwise = "/") =>
        validator.TryValidate(returnUrl, out var safe, out _) && safe is not null ? safe : otherwise;

    /// <summary>Remembers a page just before the browser leaves for the provider.</summary>
    public static async Task KeepAsync(IJSRuntime js, string state, string returnUrl)
    {
        if (string.IsNullOrEmpty(state) || returnUrl == "/")
        {
            return;
        }

        try
        {
            await js.InvokeVoidAsync("sessionStorage.setItem", Key(state), returnUrl);
        }
        catch (JSException)
        {
            // No storage, such as in a locked-down browser: signing in still works, and ends at home.
            // Opening the page again then finds the visitor signed in.
        }
    }

    /// <summary>
    /// Takes back the page kept for a sign-in, or null. The caller validates it before going there.
    /// </summary>
    public static async Task<string?> TakeAsync(IJSRuntime js, string state)
    {
        try
        {
            var returnUrl = await js.InvokeAsync<string?>("sessionStorage.getItem", Key(state));
            await js.InvokeVoidAsync("sessionStorage.removeItem", Key(state));
            return returnUrl;
        }
        catch (JSException)
        {
            return null;
        }
    }

    private static string Key(string state) => $"famick_return_{state}";
}
