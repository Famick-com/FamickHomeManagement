namespace Famick.HomeManagement.Core.DTOs.Stock;

/// <summary>
/// The largest amount or price a stock entry can hold. <c>stock</c> and <c>stock_log</c> store both as
/// <c>numeric(18,4)</c>, so anything above this fails when it is saved.
/// </summary>
public static class StockAmounts
{
    /// <summary>For <c>[Range]</c>, whose bounds are doubles. This one is exact as a double.</summary>
    public const double Max = 99_999_999_999_999;

    public const decimal MaxValue = 99_999_999_999_999m;
}
