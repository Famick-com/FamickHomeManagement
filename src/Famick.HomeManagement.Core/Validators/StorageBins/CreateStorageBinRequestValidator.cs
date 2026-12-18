using Famick.HomeManagement.Core.DTOs.StorageBins;
using FluentValidation;

namespace Famick.HomeManagement.Core.Validators.StorageBins;

public class CreateStorageBinRequestValidator : AbstractValidator<CreateStorageBinRequest>
{
    public CreateStorageBinRequestValidator()
    {
        RuleFor(x => x.Description)
            .MaximumLength(StorageBinLimits.MaxDescriptionLength)
            .WithMessage($"Description cannot exceed {StorageBinLimits.MaxDescriptionLength} characters");
    }
}
