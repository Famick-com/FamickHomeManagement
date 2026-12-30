using System.Collections.Immutable;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using Famick.HomeManagement.Core.Configuration;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Infrastructure.OAuth;
using Microsoft.AspNetCore;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using OpenIddict.Core;
using OpenIddict.Server;
using OpenIddict.Server.AspNetCore;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Famick.HomeManagement.Web.Shared.OAuth;

/// <summary>
/// Reads every request as one made to the issuer's address. OpenIddict takes it from the Host
/// header, which would let a caller choose the addresses the server publishes.
/// </summary>
internal sealed class PinAddress(OAuthServerAddress address) : IOpenIddictServerHandler<ProcessRequestContext>
{
    public static OpenIddictServerHandlerDescriptor Descriptor { get; } =
        OpenIddictServerHandlerDescriptor.CreateBuilder<ProcessRequestContext>()
            .UseSingletonHandler<PinAddress>()
            .SetOrder(OpenIddictServerAspNetCoreHandlers.ResolveRequestUri.Descriptor.Order + 1)
            .Build();

    public ValueTask HandleAsync(ProcessRequestContext context)
    {
        var request = context.Transaction.GetHttpRequest()!;
        context.BaseUri = address.Issuer;
        context.RequestUri = new UriBuilder(address.Issuer)
        {
            Path = request.Path.ToUriComponent(),
            Query = request.QueryString.ToUriComponent()
        }.Uri;
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Refuses a null character, which the database can't look up and would answer with an error.
/// </summary>
internal sealed class RefuseNulls<TContext> : IOpenIddictServerHandler<TContext>
    where TContext : BaseValidatingContext
{
    public static OpenIddictServerHandlerDescriptor Descriptor { get; } =
        OpenIddictServerHandlerDescriptor.CreateBuilder<TContext>()
            .UseSingletonHandler<RefuseNulls<TContext>>()
            .SetOrder(int.MaxValue)
            .Build();

    public ValueTask HandleAsync(TContext context)
    {
        if (context.Transaction.Request?.GetParameters().Any(p =>
                p.Key.Contains('\0') || ((ImmutableArray<string?>?)p.Value ?? []).Any(v => v?.Contains('\0') == true)) == true)
        {
            context.Reject(Errors.InvalidRequest, "The request contains a null character.");
        }
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Reads the document of a client that is identified by one, before anything looks the client up.
/// </summary>
internal sealed class RecognizeClient(ClientMetadataDocuments documents)
    : IOpenIddictServerHandler<ValidateAuthorizationRequestContext>
{
    public static OpenIddictServerHandlerDescriptor Descriptor { get; } =
        OpenIddictServerHandlerDescriptor.CreateBuilder<ValidateAuthorizationRequestContext>()
            .UseScopedHandler<RecognizeClient>()
            .SetOrder(int.MinValue)
            .Build();

    public async ValueTask HandleAsync(ValidateAuthorizationRequestContext context)
    {
        var http = context.Transaction.GetHttpRequest()!.HttpContext;
        if (context.ClientId is { Length: > 0 } clientId
            && await documents.EnsureAsync(clientId, http.Connection.RemoteIpAddress, http.RequestAborted) is { } problem)
        {
            context.Reject(Errors.InvalidRequest, problem);
        }
    }
}

/// <summary>
/// Refuses a return address on the member's own device that isn't spelled the plain way. OpenIddict
/// compares those by their parts, to let the port vary, and so takes spellings that can't be
/// answered later.
/// </summary>
internal sealed class RequirePlainReturnAddress : IOpenIddictServerHandler<ValidateAuthorizationRequestContext>
{
    public static OpenIddictServerHandlerDescriptor Descriptor { get; } =
        OpenIddictServerHandlerDescriptor.CreateBuilder<ValidateAuthorizationRequestContext>()
            .UseSingletonHandler<RequirePlainReturnAddress>()
            .SetOrder(int.MinValue)
            .Build();

    public ValueTask HandleAsync(ValidateAuthorizationRequestContext context)
    {
        if (Uri.TryCreate(context.RedirectUri, UriKind.Absolute, out var address) && address.IsLoopback
            && !OAuthClients.IsPlain(address, context.RedirectUri!))
        {
            context.Reject(Errors.InvalidRequest, "The redirect_uri is not a plain address.");
        }
        return ValueTask.CompletedTask;
    }
}

/// <summary>Tells clients that their id may be the address of a metadata document.</summary>
internal sealed class AdvertiseClientMetadata : IOpenIddictServerHandler<HandleConfigurationRequestContext>
{
    public static OpenIddictServerHandlerDescriptor Descriptor { get; } =
        OpenIddictServerHandlerDescriptor.CreateBuilder<HandleConfigurationRequestContext>()
            .UseSingletonHandler<AdvertiseClientMetadata>()
            .Build();

    public ValueTask HandleAsync(HandleConfigurationRequestContext context)
    {
        context.Metadata["client_id_metadata_document_supported"] = true;
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Answers a request to connect: first by sending the member to approve it, then, when they come
/// back with their answer, by issuing a code or a refusal.
/// </summary>
internal sealed class AskMember(
    OAuthServerAddress address,
    IOAuthConsentService consent,
    HomeManagementDbContext db,
    IOpenIddictApplicationManager clients,
    OpenIddictAuthorizationManager<OAuthConnection> connections)
    : IOpenIddictServerHandler<HandleAuthorizationRequestContext>
{
    /// <summary>
    /// The browser carries the request back to us in an address, and servers and proxies stop
    /// accepting those at around 8 KB.
    /// </summary>
    private const int MaxParametersLength = 6000;

    public static OpenIddictServerHandlerDescriptor Descriptor { get; } =
        OpenIddictServerHandlerDescriptor.CreateBuilder<HandleAuthorizationRequestContext>()
            .UseScopedHandler<AskMember>()
            .Build();

    public async ValueTask HandleAsync(HandleAuthorizationRequestContext context)
    {
        var http = context.Transaction.GetHttpRequest()!.HttpContext;
        var cancellationToken = http.RequestAborted;
        var request = context.Request;
        var parameters = Repeat(request);

        // OpenIddict lets a client with one address leave it out. OAuth 2.1 doesn't.
        if (string.IsNullOrEmpty(request.RedirectUri))
        {
            context.Reject(Errors.InvalidRequest, "The redirect_uri parameter is missing.");
            return;
        }

        if (parameters.Length > MaxParametersLength)
        {
            context.Reject(Errors.InvalidRequest, "The request is too long.");
            return;
        }

        if ((string?)request[OAuthConsentService.TicketParameter] is { Length: > 0 } ticket
            && await consent.TakeDecisionAsync(ticket, parameters, cancellationToken) is { } decision)
        {
            await AnswerAsync(context, decision, cancellationToken);
            return;
        }

        if (request.HasPromptValue(PromptValues.None))
        {
            context.Reject(Errors.InteractionRequired, "The member has to approve the connection.");
            return;
        }

        // Also reached with a ticket that is used up, for instance by the back button: ask again
        var requested = request.GetScopes();
        var requestId = await consent.SaveAsync(
            new OAuthSignIn(
                request.ClientId!,
                request.RedirectUri!,
                parameters,
                WriteRequested: requested.Contains(McpScopes.Write) || !requested.Contains(McpScopes.Read)),
            cancellationToken);

        http.Response.Headers.CacheControl = "no-store";
        http.Response.Redirect(new Uri(address.Issuer, $"{IOAuthConsentService.ConsentPath}?request={requestId}").AbsoluteUri);
        context.HandleRequest();
    }

    private async Task AnswerAsync(
        HandleAuthorizationRequestContext context, OAuthDecision decision, CancellationToken cancellationToken)
    {
        if (decision.Approval is not { } approval)
        {
            context.Reject(Errors.AccessDenied, "The member refused the connection.");
            return;
        }

        var client = await clients.FindByClientIdAsync(context.Request.ClientId!, cancellationToken);
        ImmutableArray<string> granted = approval.Write
            ? [McpScopes.Read, McpScopes.Write]
            : [McpScopes.Read];

        var connection = new OAuthConnection { TenantId = approval.TenantId, UserId = approval.UserId };
        var descriptor = new OpenIddictAuthorizationDescriptor
        {
            ApplicationId = await clients.GetIdAsync(client!, cancellationToken),
            CreationDate = approval.ApprovedAt,
            Status = Statuses.Valid,
            Subject = approval.UserId.ToString(),
            Type = AuthorizationTypes.AdHoc
        };
        descriptor.Scopes.UnionWith(granted);
        await connections.PopulateAsync(connection, descriptor, cancellationToken);
        await connections.CreateAsync(connection, cancellationToken);

        // Checked with the connection in place: whatever ends the member's access from here on
        // finds it, and whatever ended it before shows up here.
        if (!await OAuthConnections.MemberMayConnectAsync(
                db, approval.TenantId, approval.UserId, approval.Write, cancellationToken)
            || !await OAuthConnections.SessionStandsAsync(db, approval.UserId, approval.SessionId, cancellationToken))
        {
            await OAuthConnections.RevokeAsync(db, connection.Id, cancellationToken);
            context.Reject(Errors.AccessDenied, "The member's access changed. Connect again.");
            return;
        }

        var identity = new ClaimsIdentity("OAuth", Claims.Name, Claims.Role);
        identity.SetClaim(Claims.Subject, approval.UserId.ToString());
        var principal = new ClaimsPrincipal(identity);
        // offline_access is what makes OpenIddict issue a refresh token, which every client gets
        principal.SetScopes([.. granted, Scopes.OfflineAccess]);
        principal.SetResources(address.Resource);
        principal.SetAuthorizationId(connection.Id.ToString());
        context.SignIn(principal);
    }

    /// <summary>
    /// The query string that repeats a request, without any ticket. A ticket is good for exactly
    /// this, so it can't approve one request and be spent on another.
    /// </summary>
    private static string Repeat(OpenIddictRequest request)
    {
        var query = new StringBuilder();
        foreach (var (name, parameter) in request.GetParameters())
        {
            if (name == OAuthConsentService.TicketParameter)
            {
                continue;
            }

            foreach (var value in (ImmutableArray<string?>?)parameter ?? [])
            {
                query.Append(query.Length > 0 ? "&" : "")
                    .Append(UrlEncoder.Default.Encode(name)).Append('=')
                    .Append(UrlEncoder.Default.Encode(value ?? string.Empty));
            }
        }

        return query.ToString();
    }
}

/// <summary>
/// Issues tokens only while the connection stands and its member still has the access it was given.
/// </summary>
internal sealed class CheckConnection(HomeManagementDbContext db) : IOpenIddictServerHandler<HandleTokenRequestContext>
{
    public static OpenIddictServerHandlerDescriptor Descriptor { get; } =
        OpenIddictServerHandlerDescriptor.CreateBuilder<HandleTokenRequestContext>()
            .UseScopedHandler<CheckConnection>()
            .SetOrder(OpenIddictServerHandlers.Exchange.AttachPrincipal.Descriptor.Order + 500)
            .Build();

    public async ValueTask HandleAsync(HandleTokenRequestContext context)
    {
        var principal = context.Principal;
        if (Guid.TryParse(principal?.GetAuthorizationId(), out var id)
            && await db.OAuthConnections.IgnoreQueryFilters().AsNoTracking()
                .Where(c => c.Id == id && c.Status == Statuses.Valid)
                .Select(c => new { c.TenantId, c.UserId })
                .FirstOrDefaultAsync(context.CancellationToken) is { } connection
            && await OAuthConnections.MemberMayConnectAsync(
                db, connection.TenantId, connection.UserId, principal.HasScope(McpScopes.Write), context.CancellationToken))
        {
            return;
        }

        context.Reject(Errors.InvalidGrant, "The connection has ended. Connect again.");
    }
}

/// <summary>
/// A client that gives up its refresh token is disconnecting, so its connection ends and its access
/// tokens stop with it. OpenIddict would end only the one token.
/// </summary>
internal sealed class EndConnection(HomeManagementDbContext db) : IOpenIddictServerHandler<HandleRevocationRequestContext>
{
    public static OpenIddictServerHandlerDescriptor Descriptor { get; } =
        OpenIddictServerHandlerDescriptor.CreateBuilder<HandleRevocationRequestContext>()
            .UseScopedHandler<EndConnection>()
            .SetOrder(OpenIddictServerHandlers.Revocation.AttachPrincipal.Descriptor.Order + 500)
            .Build();

    public async ValueTask HandleAsync(HandleRevocationRequestContext context)
    {
        if (context.GenericTokenPrincipal.HasTokenType(TokenTypeIdentifiers.RefreshToken)
            && Guid.TryParse(context.GenericTokenPrincipal.GetAuthorizationId(), out var id))
        {
            await OAuthConnections.RevokeAsync(db, id, context.CancellationToken);
        }
    }
}
