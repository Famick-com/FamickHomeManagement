using System.Text.Json.Serialization;

namespace Famick.HomeManagement.Core.DTOs.Devices;

/// <summary>
/// The credential an approved device signs in with. It does not expire; it works until a member
/// revokes the device.
/// </summary>
public class DeviceTokenResponse
{
    /// <summary>Send as <c>Authorization: Bearer {access_token}</c>.</summary>
    [JsonPropertyName("access_token")]
    public string AccessToken { get; set; } = string.Empty;

    [JsonPropertyName("token_type")]
    public string TokenType { get; set; } = "Bearer";

    [JsonPropertyName("device_id")]
    public Guid DeviceId { get; set; }

    /// <summary>The name the approving member gave the device.</summary>
    [JsonPropertyName("device_name")]
    public string DeviceName { get; set; } = string.Empty;
}
