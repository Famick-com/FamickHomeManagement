using System.Text.Json.Serialization;

namespace Famick.HomeManagement.Core.DTOs.Devices;

/// <summary>
/// Why a poll did not return a credential (RFC 8628 §3.5). Sent with status 400.
/// </summary>
public class DeviceTokenError
{
    /// <summary>
    /// <c>authorization_pending</c> (keep polling), <c>slow_down</c> (keep polling, five seconds
    /// further apart), <c>access_denied</c> (a member said no) or <c>expired_token</c> (start
    /// again).
    /// </summary>
    [JsonPropertyName("error")]
    public string Error { get; set; } = string.Empty;

    public const string AuthorizationPending = "authorization_pending";
    public const string SlowDown = "slow_down";
    public const string AccessDenied = "access_denied";
    public const string ExpiredToken = "expired_token";
}
