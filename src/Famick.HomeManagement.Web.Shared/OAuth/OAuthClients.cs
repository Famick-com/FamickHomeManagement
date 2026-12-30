using Famick.HomeManagement.Infrastructure.OAuth;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenIddict.Abstractions;
using OpenIddict.Core;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Famick.HomeManagement.Web.Shared.OAuth;

/// <summary>What every client is allowed, however it became known.</summary>
internal static class OAuthClients
{
    public static OpenIddictApplicationDescriptor Describe(string clientId, string? secret, string? name) => new()
    {
        ClientId = clientId,
        ClientSecret = secret,
        ClientType = secret is null ? ClientTypes.Public : ClientTypes.Confidential,
        // Native is what lets a loopback address vary its port, and changes nothing else here
        ApplicationType = ApplicationTypes.Native,
        DisplayName = string.IsNullOrWhiteSpace(name) ? null : name,
        Permissions =
        {
            Permissions.Endpoints.Authorization, Permissions.Endpoints.Token, Permissions.Endpoints.Revocation,
            Permissions.GrantTypes.AuthorizationCode, Permissions.GrantTypes.RefreshToken,
            Permissions.ResponseTypes.Code
        }
    };

    /// <summary>
    /// Whether an address is spelled the one way its parts are written. One without a path means the
    /// same as one with an empty path.
    /// </summary>
    public static bool IsPlain(Uri address, string spelled) =>
        address.AbsoluteUri == spelled || address.AbsoluteUri == spelled + "/";

    /// <summary>
    /// Adds a return address from a client's document. One on the member's own computer is allowed on any port, because an
    /// app there takes whichever is free (RFC 8252 §7.3); OpenIddict reads that from an address
    /// without a port.
    /// </summary>
    public static void AllowReturnTo(OpenIddictApplicationDescriptor client, Uri address)
    {
        client.RedirectUris.Add(address);
        if (address.IsLoopback && !address.IsDefaultPort)
        {
            client.RedirectUris.Add(new UriBuilder(address) { Port = -1 }.Uri);
        }
    }
}

/// <summary>
/// A client the host sets up by hand, for an assistant that needs one. From the
/// <c>OAuthServer:Clients</c> section; a secret belongs in the environment or a secret store.
/// </summary>
public sealed class ConfiguredOAuthClient
{
    public const string SectionName = "OAuthServer:Clients";

    public string ClientId { get; set; } = string.Empty;

    public string? ClientSecret { get; set; }

    /// <summary>
    /// It has no secret and proves itself with PKCE alone. Said outright, so that a secret that went
    /// missing isn't taken for one that was never needed.
    /// </summary>
    public bool Public { get; set; }

    public string DisplayName { get; set; } = string.Empty;

    /// <summary>
    /// Where the assistant may be answered, spelled exactly as it sends them. One on the member's own
    /// computer is allowed on any port when it is written without one.
    /// </summary>
    public List<string> RedirectUris { get; set; } = [];

    /// <summary>Offer read only first, for an assistant that anyone in the room can speak to.</summary>
    public bool ReadOnlyByDefault { get; set; }

    /// <summary>It can no longer connect or renew its access. Only its id is needed then.</summary>
    public bool Disabled { get; set; }
}

/// <summary>
/// Brings the clients in the database in line with the configuration when the host starts, and
/// tries again each minute while the database can't be used.
/// </summary>
/// <remarks>
/// A client missing from the configuration is left as it is: an instance still running the previous
/// configuration would otherwise cut off one that was just added.
/// </remarks>
internal sealed class ConfiguredClientsSync(
    IServiceScopeFactory scopes, IConfiguration configuration, ILogger<ConfiguredClientsSync> logger) : BackgroundService
{
    private const int MaxClientIdLength = 500;
    private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan StartupBudget = TimeSpan.FromSeconds(10);

    /// <summary>Only what is still to be saved, so that trying again doesn't undo what another instance did since.</summary>
    private readonly List<OpenIddictApplicationDescriptor> _waiting = [];

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        _waiting.AddRange(configuration.GetSection(ConfiguredOAuthClient.SectionName).GetChildren()
            .Select(Read).OfType<OpenIddictApplicationDescriptor>());

        // Before the first request when it can be, without keeping the app from starting when it can't
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(StartupBudget);
        try
        {
            await SaveWaitingAsync(budget.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Saving the configured OAuth clients is taking long and carries on in the background");
        }

        if (_waiting.Count > 0)
        {
            await base.StartAsync(cancellationToken);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (_waiting.Count > 0)
        {
            await Task.Delay(RetryAfter, stoppingToken);
            await SaveWaitingAsync(stoppingToken);
        }
    }

    private async Task SaveWaitingAsync(CancellationToken cancellationToken)
    {
        foreach (var client in _waiting.ToList())
        {
            try
            {
                await SaveAsync(client, cancellationToken);
                _waiting.Remove(client);
            }
            catch (OpenIddictExceptions.ValidationException ex)
            {
                logger.LogError("OAuth client {ClientId} is skipped: {Problem}", client.ClientId, ex.Message);
                _waiting.Remove(client);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "OAuth client {ClientId} could not be saved and will be tried again", client.ClientId);
            }
        }
    }

    private OpenIddictApplicationDescriptor? Read(IConfigurationSection section)
    {
        ConfiguredOAuthClient? client;
        try
        {
            client = section.Get<ConfiguredOAuthClient>(options => options.ErrorOnUnknownConfiguration = true);
        }
        catch (InvalidOperationException)
        {
            // Without the exception, which can quote the value
            return Skip("it has an unknown setting, or a value of the wrong kind");
        }

        if (string.IsNullOrWhiteSpace(client?.ClientId) || client.ClientId.Length > MaxClientIdLength)
        {
            return Skip("its ClientId is missing or too long");
        }

        if (client.Disabled)
        {
            var disabled = OAuthClients.Describe(client.ClientId, secret: null, client.DisplayName);
            disabled.Permissions.Clear();
            return disabled;
        }

        var secret = string.IsNullOrWhiteSpace(client.ClientSecret) ? null : client.ClientSecret;
        if (client.Public != secret is null)
        {
            return Skip("it needs either a ClientSecret or Public set to true");
        }

        var descriptor = OAuthClients.Describe(client.ClientId, secret, client.DisplayName);
        descriptor.Settings[OAuthConsentService.ReadOnlyByDefaultSetting] = client.ReadOnlyByDefault ? "true" : "false";
        foreach (var uri in client.RedirectUris ?? [])
        {
            if (!Uri.TryCreate(uri, UriKind.Absolute, out var address))
            {
                return Skip("one of its RedirectUris is not an absolute address");
            }
            if (address.IsLoopback && !OAuthClients.IsPlain(address, uri))
            {
                return Skip($"one of its RedirectUris has to be spelled {address.AbsoluteUri}, by the assistant too");
            }
            descriptor.RedirectUris.Add(address);
        }

        return descriptor.RedirectUris.Count > 0 ? descriptor : Skip("it has no RedirectUris");

        OpenIddictApplicationDescriptor? Skip(string problem)
        {
            logger.LogError("OAuth client {Section} is skipped: {Problem}", section.Path, problem);
            return null;
        }
    }

    private async Task SaveAsync(OpenIddictApplicationDescriptor client, CancellationToken cancellationToken)
    {
        try
        {
            await SaveOnceAsync(client, cancellationToken);
        }
        catch (Exception ex) when (ex is DbUpdateException or OpenIddictExceptions.ConcurrencyException
                                       or OpenIddictExceptions.ValidationException)
        {
            // Most likely another instance starting at the same moment, whose copy is there now
            await SaveOnceAsync(client, cancellationToken);
        }
    }

    private async Task SaveOnceAsync(OpenIddictApplicationDescriptor client, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var clients = scope.ServiceProvider.GetRequiredService<OpenIddictApplicationManager<OAuthClient>>();
        if (await clients.FindByClientIdAsync(client.ClientId!, cancellationToken) is not { } known)
        {
            await clients.CreateAsync(client, cancellationToken);
            return;
        }

        known.MetadataFetchedAt = null;
        await clients.UpdateAsync(known, client, cancellationToken);
    }
}
