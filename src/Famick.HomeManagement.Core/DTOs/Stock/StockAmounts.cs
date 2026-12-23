using System.ComponentModel.DataAnnotations;

namespace Famick.HomeManagement.Core.DTOs.Stock;

/// <summary>
/// The largest amount or price a stock entry can hold. <c>stock</c> and <c>stock_log</c> store both as
/// <c>numeric(18,4)</c>, so anything above this fails when it is saved.
/// </summary>
public static class StockAmounts
{
    public const decimal MaxValue = 99_999_999_999_999m;

    public const string TooLargeMessage = "Stock amounts and prices can be at most 99,999,999,999,999.";

    internal const string MaxText = "99999999999999";
}

/// <summary>
/// An amount or price a stock entry can hold: above 0 (or 0 and up with <c>allowZero</c>), and at most
/// <see cref="StockAmounts.MaxValue"/>. Compared as decimals, so a fraction over the limit is refused too.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Parameter)]
public sealed class StockAmountRangeAttribute : RangeAttribute
{
    public StockAmountRangeAttribute(bool allowZero = false)
        : base(typeof(decimal), allowZero ? "0" : "0.0001", StockAmounts.MaxText)
    {
        ParseLimitsInInvariantCulture = true;
        ConvertValueInInvariantCulture = true;
        ErrorMessage = allowZero
            ? "{0} must be between 0 and 99,999,999,999,999."
            : "{0} must be greater than 0 and at most 99,999,999,999,999.";
    }
}
