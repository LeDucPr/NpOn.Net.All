using Controllers.NpOn.SSO.Requests;
using FluentValidation;

namespace Controllers.NpOn.SSO.Validators;

public sealed class AccountPermissionRequestValidator : AbstractValidator<AccountPermissionAddOrChangeRequest>
{
    private AccountPermissionRequestValidator()
    {
        RuleFor(x => x.AccountId).NotEmpty();
        RuleFor(x => x.Controllers).NotNull().NotEmpty();
    }

    public static FluentValidation.Results.ValidationResult ValidateRequest(AccountPermissionAddOrChangeRequest request)
        => new AccountPermissionRequestValidator().Validate(request);
}

public sealed class AccountPermissionExceptionAddOrChangeManyRequestValidator
    : AbstractValidator<AccountPermissionExceptionAddOrChangeManyRequest>
{
    private AccountPermissionExceptionAddOrChangeManyRequestValidator()
    {
        RuleFor(x => x.Controllers)
            .NotNull()
            .Must(c => c is { Length: > 0 });

        RuleFor(x => x)
            .Must(x =>
                x.AccountIds is { Length: > 0 } ||
                x.GroupIds is { Length: > 0 })
            .WithMessage("At least one of AccountIds or GroupIds must be provided (non-empty).");
    }

    public static FluentValidation.Results.ValidationResult ValidateRequest(
        AccountPermissionExceptionAddOrChangeManyRequest request)
        => new AccountPermissionExceptionAddOrChangeManyRequestValidator().Validate(request);
}
