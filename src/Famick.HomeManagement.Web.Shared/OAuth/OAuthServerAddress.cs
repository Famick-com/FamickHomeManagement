namespace Famick.HomeManagement.Web.Shared.OAuth;

/// <summary>
/// The address the OAuth server is known by, and the resource its tokens are for. Registered only
/// when the server is on.
/// </summary>
/// <param name="Issuer">The configured <c>BaseUrl</c>. Never the request's host, which a caller can choose.</param>
/// <param name="Resource">The assistant endpoint, the only thing a token opens (RFC 8707).</param>
public sealed record OAuthServerAddress(Uri Issuer, string Resource)
{
    public const string ResourcePath = "mcp";

    /// <summary>Names that only mean something inside a home or office network.</summary>
    private static readonly string[] PrivateSuffixes = [".local", ".localhost", ".lan", ".internal", ".home.arpa"];

    /// <summary>
    /// The address for a <c>BaseUrl</c>, or null with the reason when assistants could not reach
    /// it: they connect from the internet, over HTTPS, and look for the server at the root.
    /// </summary>
    public static OAuthServerAddress? From(string? baseUrl, out string? problem)
    {
        problem = null;
        // A name may end in a dot, which changes nothing about where it leads
        static string Name(Uri uri) => uri.Host.TrimEnd('.');

        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            problem = "BaseUrl is not set";
        }
        else if (!Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            problem = "BaseUrl is not an https address";
        }
        else if (uri.AbsolutePath != "/" || uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.UserInfo.Length > 0)
        {
            problem = "BaseUrl has more than a host name in it";
        }
        else if (Uri.CheckHostName(Name(uri)) != UriHostNameType.Dns
            || !Name(uri).Contains('.')
            || PrivateSuffixes.Any(suffix => Name(uri).EndsWith(suffix, StringComparison.OrdinalIgnoreCase)))
        {
            problem = "BaseUrl is not a public host name";
        }
        else
        {
            return new OAuthServerAddress(uri, new Uri(uri, ResourcePath).AbsoluteUri);
        }

        return null;
    }
}
