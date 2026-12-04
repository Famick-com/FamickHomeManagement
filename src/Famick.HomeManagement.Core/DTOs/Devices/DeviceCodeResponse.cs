using System.Text.Json.Serialization;

namespace Famick.HomeManagement.Core.DTOs.Devices;

/// <summary>
/// The codes for a device sign-in (RFC 8628 §3.2). The device shows the user code and polls with
/// the device code.
/// </summary>
public class DeviceCodeResponse
{
    /// <summary>Secret the device polls with. Never show it.</summary>
    [JsonPropertyName("device_code")]
    public string DeviceCode { get; set; } = string.Empty;

    /// <summary>What a member types to approve the device, formatted <c>XXXX-XXXX</c>.</summary>
    [JsonPropertyName("user_code")]
    public string UserCode { get; set; } = string.Empty;

    /// <summary>The page where a member enters the user code.</summary>
    [JsonPropertyName("verification_uri")]
    public string VerificationUri { get; set; } = string.Empty;

    /// <summary>The same page with the user code filled in, for a QR code.</summary>
    [JsonPropertyName("verification_uri_complete")]
    public string VerificationUriComplete { get; set; } = string.Empty;

    /// <summary>Seconds until both codes stop working.</summary>
    [JsonPropertyName("expires_in")]
    public int ExpiresIn { get; set; }

    /// <summary>Seconds the device must wait between polls.</summary>
    [JsonPropertyName("interval")]
    public int Interval { get; set; }
}
