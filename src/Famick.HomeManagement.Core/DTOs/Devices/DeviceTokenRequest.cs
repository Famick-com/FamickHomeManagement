using System.Text.Json.Serialization;

namespace Famick.HomeManagement.Core.DTOs.Devices;

/// <summary>
/// A device polling for its credential (RFC 8628 §3.4).
/// </summary>
public class DeviceTokenRequest
{
    [JsonPropertyName("device_code")]
    public string DeviceCode { get; set; } = string.Empty;
}
