namespace Famick.HomeManagement.Core.Interfaces;

/// <summary>
/// The member's side of an OAuth sign-in: what a client is asking for, and the member's answer.
/// <para>
/// A client's request to <c>/oauth/authorize</c> is saved, and the browser is sent to
/// <see cref="ConsentPath"/> with an id for it. Once the member answers, the browser goes back to
/// <c>/oauth/authorize</c> with a one-time ticket that stands for the answer.
/// </para>
/// </summary>
public interface IOAuthConsentService
{
    /// <summary>Where members answer; the page takes the id in its <c>request</c> parameter.</summary>
    const string ConsentPath = "/connect";

    /// <summary>Saves a checked request and returns the id the browser carries.</summary>
    Task<string> SaveAsync(OAuthSignIn signIn, CancellationToken cancellationToken = default);

    /// <summary>The request waiting under this id, or null when it is unknown, expired or answered.</summary>
    Task<PendingOAuthSignIn?> GetPendingAsync(string requestId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Approves a waiting request for one household. Changes are allowed only when the client asked
    /// for them, <paramref name="allowWrite"/> is set and the member may make them. The caller has
    /// checked that <paramref name="userId"/> is the signed-in member.
    /// </summary>
    Task<OAuthAnswer> ApproveAsync(
        string requestId, Guid tenantId, Guid userId, bool allowWrite, CancellationToken cancellationToken = default);

    /// <summary>Refuses a waiting request, and tells the client so.</summary>
    Task<OAuthAnswer> DenyAsync(string requestId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The answer a ticket stands for, once, and only for the request it was given to. Null
    /// otherwise.
    /// </summary>
    Task<OAuthDecision?> TakeDecisionAsync(string ticket, string parameters, CancellationToken cancellationToken = default);
}

/// <summary>A client's request, already checked by the authorization server.</summary>
/// <param name="Parameters">Everything the client sent, as the query string that repeats it.</param>
/// <param name="WriteRequested">Whether it asked to make changes, or left what it wants open.</param>
public record OAuthSignIn(string ClientId, string RedirectUri, string Parameters, bool WriteRequested);

/// <summary>What to show the member. The client chose its own name, so show where it is answered too.</summary>
public record PendingOAuthSignIn(
    string ClientId, string? ClientName, string RedirectUri, bool WriteRequested, DateTime ExpiresAt);

/// <param name="ContinueUrl">Where to send the browser next; set only when answered.</param>
public record OAuthAnswer(OAuthAnswerResult Result, string? ContinueUrl = null);

public enum OAuthAnswerResult
{
    Answered,

    /// <summary>Unknown, expired or already answered.</summary>
    NotFound,

    /// <summary>The member no longer has access to the household.</summary>
    NotAllowed
}

/// <param name="Approval">Null when the member refused.</param>
public record OAuthDecision(OAuthApproval? Approval);

public record OAuthApproval(Guid TenantId, Guid UserId, bool Write, DateTime ApprovedAt);
