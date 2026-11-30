namespace Famick.HomeManagement.Shared.Barcodes;

/// <summary>
/// How a scanned barcode was matched against a locally cached shopping list.
/// </summary>
public enum BarcodeMatchKind
{
    /// <summary>The barcode is one of the item's own barcodes.</summary>
    Direct,

    /// <summary>The barcode is a Type 2 variable-weight/price code whose item number matched.</summary>
    Type2ItemNumber
}

/// <summary>
/// A scanned barcode resolved against a cached shopping list.
/// </summary>
/// <typeparam name="TItem">The caller's list-item type.</typeparam>
/// <param name="Item">The matched list item.</param>
/// <param name="Kind">How the match was made.</param>
/// <param name="EmbeddedPrice">Price embedded in a Type 2 barcode, if any.</param>
/// <param name="EmbeddedWeight">Weight in lbs embedded in a Type 2 barcode, if any.</param>
public record BarcodeMatch<TItem>(
    TItem Item,
    BarcodeMatchKind Kind,
    decimal? EmbeddedPrice,
    decimal? EmbeddedWeight);

/// <summary>
/// Matches a scanned barcode against an already-loaded shopping list, without touching
/// the network.
/// </summary>
/// <remarks>
/// The mobile app caches every list item together with all barcodes of its linked product,
/// so the overwhelmingly common scan outcome — "this item is on my list" — is answerable on
/// the device. This type holds that logic so it can be used on both the online and offline
/// paths and unit-tested without a page or a MAUI host.
///
/// Whether an item's barcode is the scan is decided by <see cref="ScannedBarcode"/>, as on the
/// server: the barcode in any form first, then a Type 2 barcode's item number.
/// </remarks>
public static class ShoppingListBarcodeMatcher
{
    /// <summary>
    /// Finds the list item a scanned barcode belongs to.
    /// </summary>
    /// <typeparam name="TItem">The caller's list-item type.</typeparam>
    /// <param name="barcode">The scanned barcode, already scanner-normalized.</param>
    /// <param name="items">The cached list items to search, in display order.</param>
    /// <param name="barcodesOf">Every barcode associated with an item.</param>
    /// <returns>The match, or null when the barcode is not on the list.</returns>
    public static BarcodeMatch<TItem>? Match<TItem>(
        string? barcode,
        IEnumerable<TItem> items,
        Func<TItem, IEnumerable<string>> barcodesOf)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(barcodesOf);

        var scan = ScannedBarcode.From(barcode);
        if (scan == null)
            return null;

        var candidates = items as IReadOnlyCollection<TItem> ?? items.ToList();

        // The embedded price/weight travels with the match even when the item was found by its raw
        // barcode, otherwise a weighed item records as a single unit and the shopper's price is
        // silently dropped.
        if (TryFind(candidates, barcodesOf, scan.Matches, out var direct))
            return new BarcodeMatch<TItem>(direct, BarcodeMatchKind.Direct, scan.EmbeddedPrice, scan.EmbeddedWeight);

        // A Type 2 barcode's trailing digits encode the weight or price, so the raw string is
        // unique per package and rarely matches a stored barcode. Fall back to the item number,
        // standard digit position first.
        foreach (var itemNumber in scan.Type2ItemNumbers)
        {
            if (TryFind(candidates, barcodesOf, stored => stored == itemNumber, out var byItemNumber))
            {
                return new BarcodeMatch<TItem>(
                    byItemNumber, BarcodeMatchKind.Type2ItemNumber, scan.EmbeddedPrice, scan.EmbeddedWeight);
            }
        }

        return null;
    }

    private static bool TryFind<TItem>(
        IEnumerable<TItem> items,
        Func<TItem, IEnumerable<string>> barcodesOf,
        Func<string, bool> isTheScan,
        out TItem match)
    {
        foreach (var item in items)
        {
            if (barcodesOf(item)?.Any(b => !string.IsNullOrWhiteSpace(b) && isTheScan(b)) == true)
            {
                match = item;
                return true;
            }
        }

        match = default!;
        return false;
    }
}
