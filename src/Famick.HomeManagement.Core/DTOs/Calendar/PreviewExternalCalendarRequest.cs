namespace Famick.HomeManagement.Core.DTOs.Calendar;

/// <summary>
/// A pasted calendar link to check before subscribing to it.
/// </summary>
public class PreviewExternalCalendarRequest
{
    public string IcsUrl { get; set; } = string.Empty;
}
