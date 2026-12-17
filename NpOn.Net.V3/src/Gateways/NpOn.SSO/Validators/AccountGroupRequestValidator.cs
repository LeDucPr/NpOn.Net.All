using Controllers.NpOn.SSO.Requests;
using FluentValidation;

namespace Controllers.NpOn.SSO.Validators;

public sealed class AccountGroupAddOrChangeRequestValidator : AbstractValidator<AccountGroupAddOrChangeRequest>
{
    private AccountGroupAddOrChangeRequestValidator()
    {
        RuleFor(x => x.Leader).NotEmpty();
    }

    public static FluentValidation.Results.ValidationResult ValidateRequest(AccountGroupAddOrChangeRequest request)
        => new AccountGroupAddOrChangeRequestValidator().Validate(request);
}

public sealed class AccountGroupCopyRequestValidator : AbstractValidator<AccountGroupCopyRequest>
{
    public AccountGroupCopyRequestValidator()
    {
        RuleFor(x => x.Components).NotNull().NotEmpty();
        RuleForEach(x => x.Components).ChildRules(component =>
        {
            component.RuleFor(c => c.Leader).NotEmpty();
            component.RuleFor(c => c.GroupTypes).NotNull().NotEmpty();
        });
    }

    public static FluentValidation.Results.ValidationResult ValidateRequest(AccountGroupCopyRequest request)
        => new AccountGroupCopyRequestValidator().Validate(request);
}

public sealed class AccountGroupDeleteRequestValidator : AbstractValidator<AccountGroupDeleteRequest>
{
    private AccountGroupDeleteRequestValidator()
    {
        RuleFor(x => x.GroupId).NotEmpty();
        RuleFor(x => x.Leader).NotEmpty();
    }

    public static FluentValidation.Results.ValidationResult ValidateRequest(AccountGroupDeleteRequest request)
        => new AccountGroupDeleteRequestValidator().Validate(request);
}
