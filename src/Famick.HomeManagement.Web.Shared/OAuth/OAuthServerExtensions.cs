using Famick.HomeManagement.Core.Configuration;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Infrastructure.Net;
using Famick.HomeManagement.Infrastructure.OAuth;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using OpenIddict.Server;
using static OpenIddict.Server.OpenIddictServerEvents;
using static OpenIddict.Abstractions.OpenIddictConstants;
using Flags = Famick.HomeManagement.FeatureFlags.FeatureFlags;

namespace Famick.HomeManagement.Web.Shared.OAuth;

/// <summary>
/// The OAuth 2.1 authorization server that lets assistants connect to a household.
/// </summary>
/// <remarks>
/// It answers <c>/oauth/authorize</c>, <c>/oauth/token</c>, <c>/oauth/revoke</c> and
/// <c>/.well-known/oauth-authorization-server</c> from inside <c>UseAuthentication()</c>, so a host
/// adds nothing to its pipeline. It is not a way in to the API: a token opens the assistant
/// endpoint only, through <see cref="IMcpOAuthConnections"/>, and the API's own schemes don't know it.
/// </remarks>
public static class OAuthServerExtensions
{
    public static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan AccessTokenLifetime = TimeSpan.FromHours(1);

    /// <summary>Counted from the last use: every use replaces the token.</summary>
    public static readonly TimeSpan RefreshTokenLifetime = TimeSpan.FromDays(90);

    /// <summary>
    /// Adds the server when the MCP flag is on and <c>BaseUrl</c> is an address assistants can
    /// reach. Otherwise adds nothing, and says why when the flag is on.
    /// </summary>
    /// <remarks>
    /// The host persists its Data Protection keys: tokens are protected with them, so losing the
    /// keys disconnects every assistant. Instances share those keys, the database and
    /// <see cref="IOneTimeStore"/>.
    /// </remarks>
    public static IServiceCollection AddOAuthServer(
        this IServiceCollection services, IConfiguration configuration, ILogger logger)
    {
        if (!configuration.GetValue<bool>($"FeatureManagement:{Flags.McpServerEnabled}"))
        {
            return services;
        }

        var address = OAuthServerAddress.From(configuration["BaseUrl"], out var problem);
        if (address is null)
        {
            logger.LogWarning(
                "Assistants can't sign in with OAuth: {Problem}. It needs a public https address, such as https://home.example.com.",
                problem);
            return services;
        }

        services.AddSingleton(address);
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<IOAuthConsentService, OAuthConsentService>();
        services.AddScoped<IMcpOAuthConnections, McpOAuthConnections>();

        AddClients(services);

        services.AddOpenIddict()
            .AddCore(core => core
                .UseEntityFrameworkCore()
                .UseDbContext<HomeManagementDbContext>()
                .ReplaceDefaultEntities<OAuthClient, OAuthConnection, OAuthScope, OAuthToken, Guid>())
            .AddServer(server => Configure(server, address))
            // Reads tokens for the MCP endpoint, which asks for it by hand. No scheme is added, so no
            // other endpoint can be opened with one.
            .AddValidation(validation => validation
                .UseLocalServer(local => { })
                .UseDataProtection(protection => { })
                .AddAudiences(address.Resource)
                .EnableTokenEntryValidation());
        return services;
    }

    private static void AddClients(IServiceCollection services)
    {
        services.AddHostedService<ConfiguredClientsSync>();
        services.AddScoped<ClientMetadataDocuments>();
        services.AddSingleton<ClientMetadataLimiter>();

        // Not the shared fetcher: that one reaches the home network on a self-hosted server, for
        // addresses members type in. These come from anyone.
        const string name = ClientMetadataDocuments.FetcherName;
        services.AddHttpClient(name, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() =>
                OutboundHttpFetcher.CreateHandler(allowPrivateNetworks: false, ClientMetadataDocuments.FetchTimeout));
        services.AddKeyedSingleton<IOutboundHttpFetcher>(name, (sp, _) => new OutboundHttpFetcher(
            sp.GetRequiredService<IHttpClientFactory>(),
            new OutboundFetchOptions { MaxRedirects = 0 },
            allowPrivateNetworks: false,
            sp.GetRequiredService<ILogger<OutboundHttpFetcher>>(),
            name));
    }

    private static void Configure(OpenIddictServerBuilder server, OAuthServerAddress address)
    {
        server.SetIssuer(address.Issuer)
            .SetAuthorizationEndpointUris("oauth/authorize")
            .SetTokenEndpointUris("oauth/token")
            .SetRevocationEndpointUris("oauth/revoke")
            .SetConfigurationEndpointUris(".well-known/oauth-authorization-server")
            // Tokens are references that only this server can look up, so there are no keys to publish
            .SetJsonWebKeySetEndpointUris(Array.Empty<Uri>());

        server.AllowAuthorizationCodeFlow()
            .AllowRefreshTokenFlow()
            .RequireProofKeyForCodeExchange();

        server.SetAuthorizationCodeLifetime(CodeLifetime)
            .SetAccessTokenLifetime(AccessTokenLifetime)
            .SetRefreshTokenLifetime(RefreshTokenLifetime)
            // No grace period: a replaced refresh token that turns up again ends the connection
            .SetRefreshTokenReuseLeeway(null)
            .UseReferenceAccessTokens()
            .UseReferenceRefreshTokens();

        // Every client may ask for any of these; the member decides what it gets
        server.RegisterResources(address.Resource)
            .IgnoreResourcePermissions()
            .IgnoreScopePermissions();

        server.Configure(options =>
        {
            // These start with more in them than this server offers
            options.CodeChallengeMethods.Clear();
            options.CodeChallengeMethods.Add(CodeChallengeMethods.Sha256);
            options.ResponseModes.Clear();
            options.ResponseModes.Add(ResponseModes.Query);
            // Most clients have no secret to prove themselves with; PKCE stands in for it
            options.ClientAuthenticationMethods.Clear();
            options.ClientAuthenticationMethods.UnionWith(
                [ClientAuthenticationMethods.None, ClientAuthenticationMethods.ClientSecretPost, ClientAuthenticationMethods.ClientSecretBasic]);
            options.ClientAssertionTypes.Clear();
            options.Scopes.Clear();
            options.Scopes.UnionWith([McpScopes.Read, McpScopes.Write, Scopes.OfflineAccess]);
        });

        // Tokens are protected by Data Protection. OpenIddict still insists on having keys of its
        // own, which nothing here uses.
        server.UseDataProtection();
        server.AddEphemeralEncryptionKey().AddEphemeralSigningKey();

        // The issuer is https. The proxy in front may speak plain http to us.
        server.UseAspNetCore().DisableTransportSecurityRequirement();

        // The metadata is OAuth's (RFC 8414). These add OpenID Connect's, for id tokens never issued.
        server.RemoveEventHandler(OpenIddictServerHandlers.Discovery.AttachClaims.Descriptor)
            .RemoveEventHandler(OpenIddictServerHandlers.Discovery.AttachSubjectTypes.Descriptor)
            .RemoveEventHandler(OpenIddictServerHandlers.Discovery.AttachSigningAlgorithms.Descriptor);

        server.AddEventHandler(PinAddress.Descriptor)
            .AddEventHandler(RefuseNulls<ExtractAuthorizationRequestContext>.Descriptor)
            .AddEventHandler(RefuseNulls<ExtractTokenRequestContext>.Descriptor)
            .AddEventHandler(RefuseNulls<ExtractRevocationRequestContext>.Descriptor)
            .AddEventHandler(RequirePlainReturnAddress.Descriptor)
            .AddEventHandler(RecognizeClient.Descriptor)
            .AddEventHandler(AdvertiseClientMetadata.Descriptor)
            .AddEventHandler(AskMember.Descriptor)
            .AddEventHandler(CheckConnection.Descriptor)
            .AddEventHandler(EndConnection.Descriptor);
    }
}
