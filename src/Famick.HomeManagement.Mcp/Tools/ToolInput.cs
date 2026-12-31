using Famick.HomeManagement.Core.DTOs.Stock;
using FluentValidation;
using ModelContextProtocol;

namespace Famick.HomeManagement.Mcp.Tools;

/// <summary>
/// Checks what an assistant sent as the API checks what the apps send, and says what's wrong with it.
/// </summary>
internal static class ToolInput
{
    private static readonly StockAmountRangeAttribute AmountRange = new();

    /// <summary>Runs the same rules the API runs on this request.</summary>
    public static async Task CheckAsync<T>(IValidator<T> validator, T request, CancellationToken cancellationToken)
    {
        var result = await validator.ValidateAsync(request, cancellationToken);
        if (!result.IsValid)
        {
            throw new McpException(string.Join(" ", result.Errors.Select(e => e.ErrorMessage.TrimEnd('.') + ".").Distinct()));
        }
    }

    public static decimal Amount(decimal amount) => AmountRange.IsValid(amount)
        ? amount
        : throw new McpException(AmountRange.FormatErrorMessage("amount"));

    /// <summary>Text without the spaces around it, or null when there is none.</summary>
    public static string? Text(string? text, string name, int maxLength)
    {
        var trimmed = text?.Trim();
        if (trimmed?.Length > maxLength)
        {
            throw new McpException($"{name} can be at most {maxLength} characters.");
        }
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }
}
