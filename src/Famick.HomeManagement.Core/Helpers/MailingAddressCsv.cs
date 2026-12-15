using System.Text;
using Famick.HomeManagement.Core.DTOs.Contacts;

namespace Famick.HomeManagement.Core.Helpers;

/// <summary>
/// Writes a <see cref="MailingAddressExport"/> as CSV, for a spreadsheet or a Word or Avery
/// mail merge.
/// </summary>
public static class MailingAddressCsv
{
    public const string ContentType = "text/csv";

    private static readonly string[] Header =
    [
        "Name", "Address Line 1", "Address Line 2", "City", "State", "Postal Code", "Country", "Missing Address"
    ];

    /// <summary>
    /// The file's bytes: UTF-8 with a byte-order mark, which Excel needs to read accented names
    /// correctly, and CRLF between records as RFC 4180 has it.
    /// </summary>
    public static byte[] Write(IEnumerable<MailingAddressRow> rows)
    {
        var csv = new StringBuilder();
        AppendRecord(csv, Header);
        foreach (var row in rows)
        {
            AppendRecord(csv,
            [
                row.Name, row.AddressLine1, row.AddressLine2, row.City, row.StateProvince,
                row.PostalCode, row.Country, row.MissingAddress ? "true" : "false"
            ]);
        }

        return [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(csv.ToString())];
    }

    /// <summary>
    /// <c>addresses-christmas-list-2026-12-14.csv</c>: the tags' names, made safe for a file
    /// name, then the date.
    /// </summary>
    public static string FileName(IEnumerable<string> tagNames, DateOnly date)
    {
        var slug = Slug(string.Join("-", tagNames));
        if (slug.Length > 60)
            slug = slug[..60].TrimEnd('-');

        return slug.Length == 0
            ? $"addresses-{date:yyyy-MM-dd}.csv"
            : $"addresses-{slug}-{date:yyyy-MM-dd}.csv";
    }

    /// <summary>
    /// One CSV field. Quoted when it holds a comma, quote or line break. A value a spreadsheet
    /// would read as a formula gets a leading apostrophe, so it shows as typed instead of running.
    /// </summary>
    public static string Field(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        if (value[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
            value = "'" + value;

        return value.IndexOfAny([',', '"', '\r', '\n']) >= 0
            ? "\"" + value.Replace("\"", "\"\"") + "\""
            : value;
    }

    private static void AppendRecord(StringBuilder csv, IEnumerable<string?> fields)
    {
        csv.Append(string.Join(",", fields.Select(Field)));
        csv.Append("\r\n");
    }

    private static string Slug(string text)
    {
        var slug = new StringBuilder();
        foreach (var c in text.ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(c))
                slug.Append(c);
            else if (slug.Length > 0 && slug[^1] != '-')
                slug.Append('-');
        }
        return slug.ToString().Trim('-');
    }
}
