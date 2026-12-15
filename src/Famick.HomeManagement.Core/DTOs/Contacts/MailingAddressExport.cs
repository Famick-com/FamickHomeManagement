namespace Famick.HomeManagement.Core.DTOs.Contacts;

/// <summary>
/// A mailing list of households, one row each, for the tags a user picked.
/// </summary>
public class MailingAddressExport
{
    /// <summary>Names of the tags the list was built from, for the file name.</summary>
    public List<string> TagNames { get; set; } = new();

    /// <summary>Today in the household's time zone, for the file name.</summary>
    public DateOnly Date { get; set; }

    /// <summary>Households with an address first, by last name; those without one last.</summary>
    public List<MailingAddressRow> Rows { get; set; } = new();
}

/// <summary>
/// One household on a mailing list. City, state and postal code are kept apart so they map
/// straight onto the fields of a mail merge.
/// </summary>
public class MailingAddressRow
{
    public string Name { get; set; } = string.Empty;
    public string? AddressLine1 { get; set; }

    /// <summary>The contact's extra lines (apt, "c/o"), joined with commas.</summary>
    public string? AddressLine2 { get; set; }

    public string? City { get; set; }
    public string? StateProvince { get; set; }
    public string? PostalCode { get; set; }

    /// <summary>Set only when it differs from the household's own country.</summary>
    public string? Country { get; set; }

    /// <summary>The household has no usable address.</summary>
    public bool MissingAddress { get; set; }
}
