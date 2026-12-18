using Famick.HomeManagement.Core.DTOs.StorageBins;
using Famick.HomeManagement.Core.Validators.StorageBins;
using FluentValidation.TestHelper;

namespace Famick.HomeManagement.Shared.Tests.Unit.Validators;

/// <summary>A bin's description is a short note, at most <see cref="StorageBinLimits.MaxDescriptionLength"/> characters (#305).</summary>
public class StorageBinValidatorTests
{
    private readonly CreateStorageBinRequestValidator _create = new();
    private readonly UpdateStorageBinRequestValidator _update = new();

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("**Holiday Decorations**\n\n- Ornaments")]
    public void A_short_or_missing_description_is_valid(string? description)
    {
        _create.TestValidate(new CreateStorageBinRequest { Description = description }).ShouldNotHaveAnyValidationErrors();
        _update.TestValidate(new UpdateStorageBinRequest { Description = description }).ShouldNotHaveAnyValidationErrors();
    }

    [Fact]
    public void A_description_at_the_limit_is_valid()
    {
        var description = new string('a', StorageBinLimits.MaxDescriptionLength);

        _create.TestValidate(new CreateStorageBinRequest { Description = description }).ShouldNotHaveAnyValidationErrors();
        _update.TestValidate(new UpdateStorageBinRequest { Description = description }).ShouldNotHaveAnyValidationErrors();
    }

    [Fact]
    public void A_description_over_the_limit_is_rejected()
    {
        var description = new string('a', StorageBinLimits.MaxDescriptionLength + 1);

        _create.TestValidate(new CreateStorageBinRequest { Description = description })
            .ShouldHaveValidationErrorFor(x => x.Description)
            .WithErrorMessage("Description cannot exceed 2056 characters");
        _update.TestValidate(new UpdateStorageBinRequest { Description = description })
            .ShouldHaveValidationErrorFor(x => x.Description);
    }
}
