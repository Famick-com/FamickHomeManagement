using System.Text.Json;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Core.Subscription;
using Famick.HomeManagement.Infrastructure.Configuration;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Famick.HomeManagement.Infrastructure.OAuth;

/// <inheritdoc />
/// <remarks>
/// Waiting requests are rows and tickets are in <see cref="IOneTimeStore"/>, so each step can land
/// on a different instance. Only hashes of the id and the ticket are kept.
/// </remarks>
public class OAuthConsentService(
    HomeManagementDbContext context, IOneTimeStore oneTime, IMultiTenancyOptions multiTenancy, TimeProvider clock)
    : IOAuthConsentService
{
    /// <summary>The parameter that carries a ticket back to the authorization endpoint.</summary>
    public const string TicketParameter = "approval";

    public const string AuthorizePath = "/oauth/authorize";

    /// <summary>
    /// A client setting: <c>true</c> offers read only first. For assistants that anyone in the room
    /// can speak to, such as a shared speaker.
    /// </summary>
    public const string ReadOnlyByDefaultSetting = "famick:read_only_by_default";

    /// <summary>Long enough to sign in first, with a second factor.</summary>
    public static readonly TimeSpan RequestLifetime = TimeSpan.FromMinutes(10);

    /// <summary>The browser redeems it at once.</summary>
    private static readonly TimeSpan TicketLifetime = TimeSpan.FromMinutes(1);

    public async Task<string> SaveAsync(OAuthSignIn signIn, CancellationToken cancellationToken = default)
    {
        var now = clock.GetUtcNow().UtcDateTime;

        // Anyone can start a sign-in, so the abandoned ones go as new ones come
        await context.OAuthSignInRequests.Where(r => r.ExpiresAt <= now).ExecuteDeleteAsync(cancellationToken);

        var requestId = FeedTokens.Generate();
        context.OAuthSignInRequests.Add(new OAuthSignInRequest
        {
            RequestIdHash = FeedTokens.Hash(requestId),
            ClientId = signIn.ClientId,
            RedirectUri = signIn.RedirectUri,
            Parameters = signIn.Parameters,
            WriteRequested = signIn.WriteRequested,
            ExpiresAt = now + RequestLifetime
        });
        await context.SaveChangesAsync(cancellationToken);
        return requestId;
    }

    public async Task<PendingOAuthSignIn?> GetPendingAsync(string requestId, CancellationToken cancellationToken = default)
    {
        var waiting = await Waiting(requestId)
            .Select(r => new
            {
                Request = r,
                Client = context.Set<OAuthClient>()
                    .Where(c => c.ClientId == r.ClientId)
                    .Select(c => new { c.DisplayName, c.Settings })
                    .FirstOrDefault()
            })
            .FirstOrDefaultAsync(cancellationToken);
        return waiting is null
            ? null
            : new PendingOAuthSignIn(
                waiting.Request.ClientId,
                waiting.Client?.DisplayName,
                waiting.Request.RedirectUri,
                waiting.Request.WriteRequested,
                IsReadOnlyByDefault(waiting.Client?.Settings),
                waiting.Request.ExpiresAt);
    }

    public async Task<OAuthMember?> GetMemberAsync(
        Guid tenantId, Guid userId, CancellationToken cancellationToken = default)
    {
        if (!await OAuthConnections.MemberMayConnectAsync(context, tenantId, userId, write: false, cancellationToken))
        {
            return null;
        }

        var mayWrite = await OAuthConnections.MemberMayConnectAsync(context, tenantId, userId, write: true, cancellationToken);
        var household = await context.Tenants
            .IgnoreQueryFilters()
            .Where(t => t.Id == tenantId)
            .Select(t => new { t.Name, t.SubscriptionTier, t.SubscriptionExpiresAt, t.TrialEndsAt })
            .FirstAsync(cancellationToken);

        // Self-hosted households have no plan
        var now = clock.GetUtcNow().UtcDateTime;
        var planIncluded = !multiTenancy.IsMultiTenantEnabled
            || SubscriptionFeatureMap.IncludesAssistants(
                household.SubscriptionTier, household.TrialEndsAt > now, household.SubscriptionExpiresAt, now);
        return new OAuthMember(household.Name, mayWrite, planIncluded);
    }

    public async Task<OAuthAnswer> ApproveAsync(
        string requestId, Guid tenantId, Guid userId, bool allowWrite, long? sessionIssuedAt,
        CancellationToken cancellationToken = default)
    {
        var approvedAt = clock.GetUtcNow();
        var sessionStart = sessionIssuedAt ?? approvedAt.ToUnixTimeSeconds();
        if (await GetMemberAsync(tenantId, userId, cancellationToken) is not { } member
            || !await OAuthConnections.SessionStandsAsync(context, userId, sessionStart, cancellationToken))
        {
            return new OAuthAnswer(OAuthAnswerResult.NotAllowed);
        }

        if (!member.PlanIncluded)
        {
            return new OAuthAnswer(OAuthAnswerResult.PlanNotIncluded);
        }

        return await AnswerAsync(
            requestId,
            request => new OAuthApproval(
                tenantId, userId, allowWrite && member.MayWrite && request.WriteRequested, approvedAt.UtcDateTime, sessionStart),
            cancellationToken);
    }

    public Task<OAuthAnswer> DenyAsync(string requestId, CancellationToken cancellationToken = default) =>
        AnswerAsync(requestId, _ => null, cancellationToken);

    public async Task<OAuthDecision?> TakeDecisionAsync(
        string ticket, string parameters, CancellationToken cancellationToken = default)
    {
        var stored = await oneTime.TakeAsync(TicketKey(ticket), cancellationToken);
        if (stored is null)
        {
            return null;
        }

        var answer = JsonSerializer.Deserialize<Ticket>(stored)!;
        return answer.Parameters == parameters ? new OAuthDecision(answer.Approval) : null;
    }

    private async Task<OAuthAnswer> AnswerAsync(
        string requestId, Func<OAuthSignInRequest, OAuthApproval?> decide, CancellationToken cancellationToken)
    {
        var request = await Waiting(requestId).FirstOrDefaultAsync(cancellationToken);

        // Removing it is what claims it, so two answers at once can't both count
        if (request is null
            || await context.OAuthSignInRequests.Where(r => r.Id == request.Id).ExecuteDeleteAsync(cancellationToken) == 0)
        {
            return new OAuthAnswer(OAuthAnswerResult.NotFound);
        }

        var ticket = FeedTokens.Generate();
        await oneTime.SetAsync(
            TicketKey(ticket),
            JsonSerializer.Serialize(new Ticket(request.Parameters, decide(request))),
            TicketLifetime,
            cancellationToken);
        return new OAuthAnswer(
            OAuthAnswerResult.Answered, $"{AuthorizePath}?{request.Parameters}&{TicketParameter}={ticket}");
    }

    /// <summary>OpenIddict keeps a client's settings as a JSON object of strings.</summary>
    private static bool IsReadOnlyByDefault(string? settings) =>
        !string.IsNullOrEmpty(settings)
        && JsonSerializer.Deserialize<Dictionary<string, string>>(settings)!
            .GetValueOrDefault(ReadOnlyByDefaultSetting) == "true";

    private IQueryable<OAuthSignInRequest> Waiting(string requestId)
    {
        var hash = FeedTokens.Hash(requestId);
        var now = clock.GetUtcNow().UtcDateTime;
        return context.OAuthSignInRequests.AsNoTracking().Where(r => r.RequestIdHash == hash && r.ExpiresAt > now);
    }

    private static string TicketKey(string ticket) => $"oauth-approval:{FeedTokens.Hash(ticket)}";

    private sealed record Ticket(string Parameters, OAuthApproval? Approval);
}
