using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading.RateLimiting;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Infrastructure.OAuth;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenIddict.Abstractions;
using OpenIddict.Core;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Famick.HomeManagement.Web.Shared.OAuth;

/// <summary>
/// Recognizes a client by the document its id is the address of, which holds its name and the
/// addresses it may be answered at (OAuth Client ID Metadata Documents).
/// </summary>
/// <remarks>
/// What a document says is kept as an ordinary client, so everything after this treats it as one.
/// Anyone can name any address here without signing in, so a fetch reaches public addresses only,
/// follows no redirect, and is limited in size, time and number.
/// </remarks>
internal sealed class ClientMetadataDocuments(
    HomeManagementDbContext db,
    OpenIddictApplicationManager<OAuthClient> clients,
    [FromKeyedServices(ClientMetadataDocuments.FetcherName)] IOutboundHttpFetcher fetcher,
    ClientMetadataLimiter limiter,
    TimeProvider clock,
    ILogger<ClientMetadataDocuments> logger)
{
    /// <summary>The fetcher, and its HTTP client, that refuse internal addresses on every host.</summary>
    public const string FetcherName = "famick-oauth-client-metadata";

    public static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(5);

    /// <summary>How long a document is used before it is read again.</summary>
    public static readonly TimeSpan FreshFor = TimeSpan.FromHours(24);

    /// <summary>How long the last good copy serves while the client's site can't be reached.</summary>
    public static readonly TimeSpan UsableFor = TimeSpan.FromDays(7);

    /// <summary>How long a client nobody connected through stays, since anyone can add one.</summary>
    private static readonly TimeSpan UnusedFor = TimeSpan.FromHours(1);

    private const int MaxDocumentBytes = 10 * 1024;
    private const int MaxClientIdLength = 500;
    private const int MaxRedirectUris = 20;
    private const int MaxRedirectUriLength = 1000;
    private const int MaxNameLength = 200;

    /// <summary>
    /// Makes sure a client identified by a document is known and up to date. Returns why it can't be
    /// used, or null when it can, or when the id isn't an address and is looked up as usual.
    /// </summary>
    public async Task<string?> EnsureAsync(string clientId, IPAddress? caller, CancellationToken cancellationToken)
    {
        if (!clientId.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        const string unreadable = "The client's metadata document could not be read.";
        const string notAnAddress = "The client_id is not a valid metadata document address.";
        if (clientId.Length > MaxClientIdLength || !clientId.All(c => c is > ' ' and <= '~'))
        {
            return notAnAddress;
        }

        // Not through the manager, which would remember for the rest of the request that there is none
        var known = await db.Set<OAuthClient>().SingleOrDefaultAsync(c => c.ClientId == clientId, cancellationToken);
        var now = clock.GetUtcNow().UtcDateTime;
        if (known is { MetadataFetchedAt: null } || known?.MetadataFetchedAt > now - FreshFor)
        {
            return null;
        }

        if (!IsDocumentAddress(clientId, out var address))
        {
            return notAnAddress;
        }

        if (!limiter.TryTake(caller, isKnown: known is not null))
        {
            // However old the copy is: other callers using up the limit must not shut out a known client.
            // One that was refused stays refused until its document can be used again.
            if (known?.MetadataFetchedAt == OAuthClient.MetadataRefused)
            {
                return unreadable;
            }
            return known is not null ? null : "Too many new clients are connecting. Try again in a minute.";
        }

        OpenIddictApplicationDescriptor document;
        try
        {
            var fetched = await fetcher.GetAsync(
                address, MaxDocumentBytes, new Dictionary<string, string> { ["Accept"] = "application/json" },
                FetchTimeout, cancellationToken);
            document = Read(clientId, fetched.Body);
        }
        catch (OutboundFetchException ex)
        {
            logger.LogInformation("A client's metadata document could not be read: {Failure} {Status}", ex.Failure, ex.StatusCode);
            if (IsPassing(ex))
            {
                return known?.MetadataFetchedAt > now - UsableFor ? null : unreadable;
            }
            await RememberRefusalAsync(known, cancellationToken);
            return unreadable;
        }
        catch (InvalidDocumentException ex)
        {
            await RememberRefusalAsync(known, cancellationToken);
            return ex.Message;
        }

        try
        {
            if (known is null)
            {
                await OAuthConnections.RemoveUnusedClientsAsync(db, now - UnusedFor, cancellationToken);
                known = new OAuthClient { MetadataFetchedAt = now };
                await clients.PopulateAsync(known, document, cancellationToken);
                await clients.CreateAsync(known, cancellationToken);
            }
            else
            {
                known.MetadataFetchedAt = now;
                await clients.UpdateAsync(known, document, cancellationToken);
            }
            return null;
        }
        catch (Exception ex) when (ex is DbUpdateException or OpenIddictExceptions.ConcurrencyException
                                       or OpenIddictExceptions.ValidationException)
        {
            // Another request may have saved the same document first, and that copy will do
            db.ChangeTracker.Clear();
            var oldest = now - FreshFor;
            return await db.Set<OAuthClient>().AnyAsync(
                    c => c.ClientId == clientId && c.MetadataFetchedAt > oldest, cancellationToken)
                ? null
                : "The client's metadata document is not valid.";
        }
    }

    /// <summary>
    /// Stops the saved copy from being used until the document has been read again, unless another
    /// request has just done that.
    /// </summary>
    private async Task RememberRefusalAsync(OAuthClient? known, CancellationToken cancellationToken)
    {
        if (known is null)
        {
            return;
        }

        var read = known.MetadataFetchedAt;
        await db.Set<OAuthClient>()
            .Where(c => c.Id == known.Id && c.MetadataFetchedAt == read)
            .ExecuteUpdateAsync(c => c.SetProperty(x => x.MetadataFetchedAt, OAuthClient.MetadataRefused), cancellationToken);
    }

    /// <summary>
    /// Whether an id is an address a document can be at: https, with a path, and spelled the one way
    /// that names it, since the document has to repeat it exactly.
    /// </summary>
    private static bool IsDocumentAddress(string clientId, out Uri address) =>
        Uri.TryCreate(clientId, UriKind.Absolute, out address!)
        && address.Scheme == Uri.UriSchemeHttps
        && address.AbsoluteUri == clientId
        && address.AbsolutePath != "/"
        && address.UserInfo.Length == 0
        && !clientId.Contains('#');

    /// <summary>The client's site being down, rather than an answer that the document is gone.</summary>
    private static bool IsPassing(OutboundFetchException ex) =>
        ex.Failure is OutboundFetchFailure.Unreachable or OutboundFetchFailure.TimedOut
        || ex.StatusCode is 429 or >= 500;

    private static OpenIddictApplicationDescriptor Read(string clientId, byte[] body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            return Read(clientId, json.RootElement);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // Text that isn't valid Unicode is noticed only when it is read, as an invalid operation
            throw new InvalidDocumentException("The client's metadata document is not valid JSON.");
        }
    }

    private static OpenIddictApplicationDescriptor Read(string clientId, JsonElement document)
    {
        if (document.ValueKind != JsonValueKind.Object || Text(document, "client_id") != clientId)
        {
            throw new InvalidDocumentException("The client's metadata document is for another client_id.");
        }

        // A public document can't hold a secret
        if (document.TryGetProperty("client_secret", out _) || !CanUsePkceAlone(document))
        {
            throw new InvalidDocumentException("The client's metadata document asks for an unsupported token_endpoint_auth_method.");
        }

        var descriptor = OAuthClients.Describe(clientId, secret: null, Name(Text(document, "client_name")));
        if (document.TryGetProperty("redirect_uris", out var uris) && uris.ValueKind == JsonValueKind.Array)
        {
            foreach (var uri in uris.EnumerateArray().Take(MaxRedirectUris))
            {
                if (uri.ValueKind == JsonValueKind.String && IsReturnAddress(uri.GetString()!, out var address))
                {
                    OAuthClients.AllowReturnTo(descriptor, address);
                }
            }
        }

        return descriptor.RedirectUris.Count > 0
            ? descriptor
            : throw new InvalidDocumentException("The client's metadata document lists no usable redirect_uris.");
    }

    /// <summary>
    /// Whether the client can do without proof of its own beyond PKCE. Signed assertions aren't supported, but a
    /// client that prefers them may list this way too, and then picks the one it shares with this server's metadata.
    /// </summary>
    private static bool CanUsePkceAlone(JsonElement document)
    {
        if (document.TryGetProperty("token_endpoint_auth_methods_supported", out var supported)
            && supported.ValueKind == JsonValueKind.Array
            && supported.EnumerateArray().Any(m => m.ValueKind == JsonValueKind.String && m.ValueEquals(ClientAuthenticationMethods.None)))
        {
            return true;
        }

        return !document.TryGetProperty("token_endpoint_auth_method", out _)
            ? supported.ValueKind != JsonValueKind.Array
            : Text(document, "token_endpoint_auth_method") == ClientAuthenticationMethods.None;
    }

    /// <summary>A website, or an app listening on the member's own computer.</summary>
    private static bool IsReturnAddress(string value, out Uri address) =>
        Uri.TryCreate(value, UriKind.Absolute, out address!)
        && !value.Any(char.IsControl)
        && (address.Scheme == Uri.UriSchemeHttps || (address.Scheme == Uri.UriSchemeHttp && address.IsLoopback))
        && value.Length <= MaxRedirectUriLength
        && address.UserInfo.Length == 0
        && address.Fragment.Length == 0
        // Reserved for the answer, so OpenIddict refuses it
        && !QueryHelpers.ParseQuery(address.Query).ContainsKey("iss");

    private static string? Text(JsonElement document, string property) =>
        document.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string? Name(string? name)
    {
        // The database takes no null characters
        var text = name?.Replace("\0", "").Trim();
        if (text is not { Length: > MaxNameLength })
        {
            return text;
        }

        // Not through the middle of a character that takes two
        return text[..(char.IsHighSurrogate(text[MaxNameLength - 1]) ? MaxNameLength - 1 : MaxNameLength)];
    }

    private sealed class InvalidDocumentException(string message) : Exception(message);
}

/// <summary>
/// How many documents are fetched, so that asking for them can't be used to flood another site or
/// this one. Counted on each instance, with known clients apart from new ones, so that a crowd of
/// new ones doesn't keep the known ones from being read again.
/// </summary>
internal sealed class ClientMetadataLimiter : IDisposable
{
    public const int PerCaller = 10;
    public const int Overall = 60;

    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly PartitionedRateLimiter<(IPAddress? Caller, bool IsKnown)> _limiter = PartitionedRateLimiter.CreateChained(
        PartitionedRateLimiter.Create<(IPAddress? Caller, bool IsKnown), string>(r => Fixed(Network(r.Caller), PerCaller)),
        PartitionedRateLimiter.Create<(IPAddress? Caller, bool IsKnown), bool>(r => Fixed(r.IsKnown, Overall)));

    public bool TryTake(IPAddress? caller, bool isKnown)
    {
        using var lease = _limiter.AttemptAcquire((caller, isKnown));
        return lease.IsAcquired;
    }

    public void Dispose() => _limiter.Dispose();

    private static RateLimitPartition<TKey> Fixed<TKey>(TKey key, int limit) =>
        RateLimitPartition.GetFixedWindowLimiter(
            key, _ => new FixedWindowRateLimiterOptions { PermitLimit = limit, Window = Window });

    /// <summary>One IPv6 connection comes with a whole /64 of addresses to call from.</summary>
    private static string Network(IPAddress? caller)
    {
        if (caller is { IsIPv4MappedToIPv6: true })
        {
            caller = caller.MapToIPv4();
        }

        return caller?.AddressFamily == AddressFamily.InterNetworkV6
            ? Convert.ToHexString(caller.GetAddressBytes(), 0, 8)
            : caller?.ToString() ?? "";
    }
}
