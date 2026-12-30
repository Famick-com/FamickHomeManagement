using System.Globalization;
using System.Net;
using System.Text;
using Famick.HomeManagement.Core.DTOs.OAuth;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Web.Shared.Authorization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Famick.HomeManagement.Web.Shared.Controllers;

/// <summary>
/// Where a signed-in member answers an assistant that asks to connect, from the <c>/connect</c> page.
/// </summary>
/// <remarks>
/// The authorization endpoint can't see who is signed in, so it saves the request and the page
/// brings it here. The answer is a one-time address that takes the browser back.
/// </remarks>
[ApiController]
[Route("api/auth/connect")]
[Authorize]
public class ConnectApiController : ControllerBase
{
    private const long BodyLimit = 4 * 1024;

    private readonly ITenantProvider _tenantProvider;
    private readonly IOAuthConsentService? _consent;

    /// <param name="tenantProvider">The signed-in member and their household.</param>
    /// <param name="consent">Registered only while the host runs the OAuth server.</param>
    public ConnectApiController(ITenantProvider tenantProvider, IOAuthConsentService? consent = null)
    {
        _tenantProvider = tenantProvider;
        _consent = consent;
    }

    /// <summary>
    /// The assistant waiting under a request, and what the caller may allow it
    /// </summary>
    [HttpGet("pending/{requestId}")]
    [ProducesResponseType(typeof(PendingConnectionDto), 200)]
    [ProducesResponseType(401)]
    [ProducesResponseType(403)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> Pending(string requestId, CancellationToken cancellationToken)
    {
        if (_consent is null || await _consent.GetPendingAsync(requestId, cancellationToken) is not { } pending)
        {
            return RequestNotFound();
        }

        if (_tenantProvider.TenantId is not { } tenantId || _tenantProvider.UserId is not { } userId)
        {
            return SignInFirst();
        }

        if (await _consent.GetMemberAsync(tenantId, userId, cancellationToken) is not { } member)
        {
            return NotAllowed();
        }

        // Without knowing where the answer goes, there is nothing to agree to
        if (Describe(pending.RedirectUri) is not var (returnsTo, thisDevice))
        {
            return RequestNotFound();
        }

        return Ok(new PendingConnectionDto
        {
            ClientName = DisplayName(pending.ClientName) ?? returnsTo,
            ReturnsTo = returnsTo,
            ReturnsToThisDevice = thisDevice,
            HouseholdName = member.HouseholdName,
            WriteRequested = pending.WriteRequested,
            MayAllowWrite = member.MayWrite,
            ReadOnlyByDefault = pending.ReadOnlyByDefault,
            PlanIncluded = member.PlanIncluded,
            ExpiresAt = pending.ExpiresAt
        });
    }

    /// <summary>
    /// Lets the assistant connect to the caller's household
    /// </summary>
    /// <remarks>
    /// Any member may, since the connection never does more than their role allows. Needs a recent
    /// sign-in, because the connection outlasts it.
    /// </remarks>
    [HttpPost("approve")]
    [NoRolePolicy("The connection acts as the caller; changes need the Editor role, checked in the service.")]
    [StepUp]
    [RequestSizeLimit(BodyLimit)]
    [ProducesResponseType(typeof(ConnectionAnswerDto), 200)]
    [ProducesResponseType(401)]
    [ProducesResponseType(403)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> Approve(
        [FromBody] ApproveConnectionRequest request, CancellationToken cancellationToken)
    {
        if (_consent is null)
        {
            return RequestNotFound();
        }

        if (_tenantProvider.TenantId is not { } tenantId || _tenantProvider.UserId is not { } userId)
        {
            return SignInFirst();
        }

        long? sessionIssuedAt = long.TryParse(
            User.FindFirst("iat")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var iat) ? iat : null;
        return Answered(await _consent.ApproveAsync(
            request.RequestId, tenantId, userId, request.AllowWrite, sessionIssuedAt, cancellationToken));
    }

    /// <summary>
    /// Refuses the assistant, and tells it so
    /// </summary>
    [HttpPost("deny")]
    [NoRolePolicy("Refusing an assistant grants nothing and changes no household data.")]
    [RequestSizeLimit(BodyLimit)]
    [ProducesResponseType(typeof(ConnectionAnswerDto), 200)]
    [ProducesResponseType(401)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> Deny(
        [FromBody] DenyConnectionRequest request, CancellationToken cancellationToken) =>
        _consent is null
            ? RequestNotFound()
            : Answered(await _consent.DenyAsync(request.RequestId, cancellationToken));

    private IActionResult Answered(OAuthAnswer answer)
    {
        switch (answer.Result)
        {
            case OAuthAnswerResult.Answered:
                // The address carries a ticket that stands for the answer
                Response.Headers.CacheControl = "no-store";
                return Ok(new ConnectionAnswerDto { ContinueUrl = answer.ContinueUrl! });
            case OAuthAnswerResult.NotAllowed:
                return NotAllowed();
            case OAuthAnswerResult.PlanNotIncluded:
                return StatusCode(403, new { error_message = "Connecting an assistant needs an active Home plan." });
            default:
                return RequestNotFound();
        }
    }

    /// <summary>
    /// The part of a return address that says who gets the answer. The host is in its ASCII form, so
    /// a look-alike of a known name shows as what it is. Null when it can't be told.
    /// </summary>
    private static (string ReturnsTo, bool ThisDevice)? Describe(string redirectUri)
    {
        string host;
        if (!Uri.TryCreate(redirectUri, UriKind.Absolute, out var uri))
        {
            return null;
        }

        try
        {
            host = uri.IdnHost;
        }
        catch (UriFormatException)
        {
            return null;
        }

        var web = uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp;
        if (host.Length == 0)
        {
            return web ? null : ($"{uri.Scheme}:", true);
        }

        var shown = uri.HostNameType == UriHostNameType.IPv6 ? $"[{host}]" : host;
        var port = uri.IsDefaultPort || uri.Port < 0 ? "" : $":{uri.Port}";
        return ($"{uri.Scheme}://{shown}{port}", !web || IsThisDevice(host));
    }

    private static bool IsThisDevice(string host)
    {
        if (IPAddress.TryParse(host, out var address))
        {
            return IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any);
        }

        var name = host.TrimEnd('.');
        return name.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The client chose its name, so what could disguise the text around it goes: line breaks,
    /// characters that can't be seen or that reverse the reading direction, and excess length.
    /// </summary>
    private static string? DisplayName(string? name)
    {
        const int maxLength = 80;

        var visible = new StringBuilder();
        var length = 0;
        foreach (var rune in (name ?? "").EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (category == UnicodeCategory.Format
                // An accent with no letter before it
                || (category == UnicodeCategory.NonSpacingMark && visible.Length == 0))
            {
                continue;
            }

            if (length == maxLength)
            {
                return visible.ToString().TrimEnd() + "…";
            }

            if (Rune.IsWhiteSpace(rune) || Rune.IsControl(rune) || BlankLetters.Contains(rune.Value))
            {
                // One space at most, and none to start with
                if (visible.Length == 0 || visible[^1] == ' ')
                {
                    continue;
                }
                visible.Append(' ');
            }
            else
            {
                visible.Append(rune);
            }
            length++;
        }

        return visible.Length == 0 ? null : visible.ToString().TrimEnd();
    }

    /// <summary>Letters and symbols that show as nothing: the Hangul fillers and the empty Braille cell.</summary>
    private static readonly int[] BlankLetters = [0x115F, 0x1160, 0x2800, 0x3164, 0xFFA0];

    private NotFoundObjectResult RequestNotFound() =>
        NotFound(new { error_message = "That request isn't waiting for an answer. It may have expired; connect again from the assistant." });

    private UnauthorizedObjectResult SignInFirst() =>
        Unauthorized(new { error_message = "Sign in to connect an assistant." });

    private ObjectResult NotAllowed() =>
        StatusCode(403, new { error_message = "You can't connect an assistant right now. Sign in again and retry." });
}
