using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Shared.Barcodes;
using Microsoft.EntityFrameworkCore;

namespace Famick.HomeManagement.Infrastructure.Services;

/// <summary>How a household barcode row matched a scan, strongest first.</summary>
internal enum ProductBarcodeMatchKind
{
    /// <summary>The row is one of a Type 2 barcode's item numbers.</summary>
    Type2ItemNumber,

    /// <summary>The row is the scan as read, or its parsed core.</summary>
    Exact,

    /// <summary>The row is the same barcode in another form (a 13-digit EAN for a 12-digit UPC-A, say).</summary>
    Equivalent
}

/// <summary>A household barcode row that is a scanned barcode.</summary>
internal sealed record ProductBarcodeMatch(
    Guid Id,
    Guid ProductId,
    string Barcode,
    bool IsCatalogChild,
    string? Note,
    bool IsType2Row,
    ProductBarcodeMatchKind Kind);

/// <summary>
/// Finds the household's barcode rows for a scan, by the rules in <see cref="ScannedBarcode"/>. Every
/// server lookup of a scanned barcode goes through here, so a barcode resolves the same way whichever
/// endpoint the scan reached; each caller then decides which match names its product.
/// </summary>
internal static class ProductBarcodeMatcher
{
    /// <summary>
    /// The rows holding the scan as read, its parsed core or one of its Type 2 item numbers, all found
    /// through the barcode index. Then, only when none of those belongs to a product of the household's
    /// own (on a miss, or when only a catalog child barcode copied onto a generic product matched), the
    /// rows holding the same barcode in another form.
    /// </summary>
    public static async Task<List<ProductBarcodeMatch>> MatchProductBarcodesAsync(
        this HomeManagementDbContext context,
        ScannedBarcode scan,
        CancellationToken ct)
    {
        var keys = scan.Variants.Concat(scan.Type2ItemNumbers).Distinct().ToList();
        var matches = (await context.ProductBarcodes
                .Where(pb => keys.Contains(pb.Barcode))
                .Select(pb => new { pb.Id, pb.ProductId, pb.Barcode, pb.IsCatalogChild, pb.Note, pb.Type2Prefix })
                .ToListAsync(ct))
            .Select(r => new ProductBarcodeMatch(r.Id, r.ProductId, r.Barcode, r.IsCatalogChild, r.Note,
                r.Type2Prefix != null,
                scan.Variants.Contains(r.Barcode) ? ProductBarcodeMatchKind.Exact : ProductBarcodeMatchKind.Type2ItemNumber))
            .ToList();

        if (matches.Any(m => !m.IsCatalogChild) || !scan.HasEquivalentForms)
            return matches;

        // The substring predicate can't use the barcode index, so it reads every barcode row of the
        // household; only the columns the comparison needs come back.
        var coreData = scan.CoreData;
        var equivalent = await context.ProductBarcodes
            .Where(pb => pb.Barcode.Contains(coreData))
            .Select(pb => new { pb.Id, pb.ProductId, pb.Barcode, pb.IsCatalogChild, pb.Note, pb.Type2Prefix })
            .ToListAsync(ct);

        matches.AddRange(equivalent
            .Where(r => scan.Matches(r.Barcode) && matches.All(m => m.Id != r.Id))
            .Select(r => new ProductBarcodeMatch(r.Id, r.ProductId, r.Barcode, r.IsCatalogChild, r.Note,
                r.Type2Prefix != null, ProductBarcodeMatchKind.Equivalent)));
        return matches;
    }
}
