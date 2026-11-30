using Famick.HomeManagement.Plugin.Abstractions;

namespace Famick.HomeManagement.Shared.Barcodes;

/// <summary>
/// A scanned barcode, and which stored barcodes are the same one. These are the rules every barcode
/// lookup follows: products/by-barcode, a scan against a shopping list (on the server or against the
/// app's cached list), and a master catalog child scan.
/// </summary>
/// <remarks>
/// A stored barcode is the scan when it is one of its <see cref="Variants"/> (the scan as read, or its
/// parsed core), or when both parse to the same barcode: a 13-digit EAN stored for a 12-digit UPC-A,
/// say. A Type 2 barcode embeds a weight or price, so it also matches its item number at either digit
/// position stores use (<see cref="Type2ItemNumbers"/>).
///
/// A database can't compare parsed forms, so a lookup there finds candidates with
/// <see cref="CoreData"/> as a substring and keeps those that <see cref="Matches"/>. The substring is
/// only how the candidates are found; whether a stored barcode is the scan is decided here.
/// </remarks>
public sealed class ScannedBarcode
{
    private readonly Barcode? _parsed;

    private ScannedBarcode(string raw, Barcode? parsed, Type2BarcodeInfo? type2, IReadOnlyList<string> type2ItemNumbers)
    {
        Raw = raw;
        _parsed = parsed;
        Type2 = type2;
        Type2ItemNumbers = type2ItemNumbers;
        CoreData = parsed?.Data ?? raw;
        Variants = parsed != null && parsed.Data != raw ? [raw, parsed.Data] : [raw];
    }

    /// <summary>The barcode as read, trimmed.</summary>
    public string Raw { get; }

    /// <summary>The scan as read, then its parsed core when that differs: the forms to look up as they are.</summary>
    public IReadOnlyList<string> Variants { get; }

    /// <summary>The parsed core of the barcode, or the scan as read when it doesn't parse.</summary>
    public string CoreData { get; }

    /// <summary>Whether the barcode parsed, so that stored barcodes in another form can be the same one.</summary>
    public bool IsParsed => _parsed != null;

    /// <summary>
    /// Whether to look for stored barcodes in another form: the scan parsed, to a core long enough to
    /// search for.
    /// </summary>
    public bool HasEquivalentForms => _parsed != null && CoreData.Length > 0 && CoreData != "0";

    /// <summary>The weight or price a Type 2 barcode embeds, or null for any other barcode.</summary>
    public Type2BarcodeInfo? Type2 { get; }

    /// <summary>A Type 2 barcode's item numbers, standard digit position first. Empty for any other barcode.</summary>
    public IReadOnlyList<string> Type2ItemNumbers { get; }

    /// <summary>The price a Type 2 barcode embeds, if it embeds one.</summary>
    public decimal? EmbeddedPrice => Type2?.EmbeddingType == Type2EmbeddingType.Price ? Type2.EmbeddedValue : null;

    /// <summary>The weight in lbs a Type 2 barcode embeds, if it embeds one.</summary>
    public decimal? EmbeddedWeight => Type2?.EmbeddingType == Type2EmbeddingType.Weight ? Type2.EmbeddedValue : null;

    /// <summary>The scan, or null when there is nothing to scan.</summary>
    public static ScannedBarcode? From(string? barcode)
    {
        var raw = barcode?.Trim();
        if (string.IsNullOrEmpty(raw))
            return null;

        BarcodeParser.TryParse(raw, out var parsed);

        Type2BarcodeInfo? type2 = null;
        var itemNumbers = new List<string>();
        if (WeightBarcodeParser.IsType2Barcode(raw))
        {
            // US standard is digits 1-5; some stores use 2-6.
            type2 = WeightBarcodeParser.ParseType2Barcode(raw);
            var alternate = WeightBarcodeParser.ParseType2Barcode(raw, 2);
            foreach (var itemNumber in new[] { type2?.ItemNumber, alternate?.ItemNumber })
            {
                if (!string.IsNullOrEmpty(itemNumber) && !itemNumbers.Contains(itemNumber))
                    itemNumbers.Add(itemNumber);
            }
        }

        return new ScannedBarcode(raw, parsed, type2, itemNumbers);
    }

    /// <summary>Whether a stored barcode is this one, in any form.</summary>
    public bool Matches(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored))
            return false;

        return Variants.Any(v => v.Equals(stored, StringComparison.OrdinalIgnoreCase))
            || (_parsed != null && BarcodeParser.TryParse(stored, out var other) && other!.Equals(_parsed));
    }

    /// <summary>Whether a stored barcode is one of this Type 2 barcode's item numbers.</summary>
    public bool MatchesItemNumber(string? stored) =>
        !string.IsNullOrWhiteSpace(stored) && Type2ItemNumbers.Contains(stored);
}
