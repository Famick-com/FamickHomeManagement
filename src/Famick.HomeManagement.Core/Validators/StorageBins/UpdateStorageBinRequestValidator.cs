using Famick.HomeManagement.Core.DTOs.StorageBins;
using FluentValidation;

namespace Famick.HomeManagement.Core.Validators.StorageBins;

public class UpdateStorageBinRequestValidator : AbstractValidator<UpdateStorageBinRequest>
{
    public UpdateStorageBinRequestValidator()
    {
        RuleFor(x => x.Description)
            .MaximumLength(StorageBinLimits.MaxDescriptionLength)
            .WithMessage($"Description cannot exceed {StorageBinLimits.MaxDescriptionLength} characters");
    }
}
