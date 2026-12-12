using Famick.HomeManagement.Domain.Enums;

namespace Famick.HomeManagement.Core.DTOs.Notifications;

public class NotificationPreferenceDto
{
    public MessageType MessageType { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public bool EmailEnabled { get; set; }
    public bool PushEnabled { get; set; }
    public bool InAppEnabled { get; set; }
    public bool SmsEnabled { get; set; }

    // Which channels the type can be delivered on. Push is always offered. A client hides the
    // switches for the others when these are false; older servers don't send them.
    public bool SupportsEmail { get; set; } = true;
    public bool SupportsInApp { get; set; } = true;
    public bool SupportsSms { get; set; } = true;
}
