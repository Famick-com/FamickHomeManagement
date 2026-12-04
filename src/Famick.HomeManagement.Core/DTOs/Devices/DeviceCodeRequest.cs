using System.Text.Json.Serialization;

namespace Famick.HomeManagement.Core.DTOs.Devices;

/// <summary>
/// Starts a device sign-in. Field names follow RFC 8628.
/// </summary>
public class DeviceCodeRequest
{
    /// <summary>
    /// What the device calls itself, such as "Living Room". The approving member sees it and can
    /// change it.
    /// </summary>
    [JsonPropertyName("client_name")]
    public string? ClientName { get; set; }
}
