namespace Famick.HomeManagement.Core.DTOs.Authentication;

/// <summary>
/// Request to refresh an access token
/// </summary>
public class RefreshTokenRequest
{
    /// <summary>
    /// The refresh token to use for generating a new access token
    /// </summary>
    public string RefreshToken { get; set; } = string.Empty;

    /// <summary>
    /// Optional. A random value the client keeps with this refresh token and sends with every
    /// refresh of it. If the client never receives a refresh's answer, it still holds the token it
    /// sent; sending that token again with the same key gets new tokens rather than ending the
    /// session. A client without one is unaffected.
    /// </summary>
    public string? RetryKey { get; set; }
}
