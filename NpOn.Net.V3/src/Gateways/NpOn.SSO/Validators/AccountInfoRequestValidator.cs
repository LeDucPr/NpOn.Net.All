using Controllers.NpOn.SSO.Requests;
using FluentValidation;

namespace Controllers.NpOn.SSO.Validators;

public sealed class AccountInfoAddOrChangeRequestValidator : AbstractValidator<AccountInfoAddOrChangeRequest>
{
    private AccountInfoAddOrChangeRequestValidator()
    {
    }

    public static FluentValidation.Results.ValidationResult ValidateRequest(AccountInfoAddOrChangeRequest request)
        => new AccountInfoAddOrChangeRequestValidator().Validate(request);
}

public sealed class AccountAddressesAddOrChangeRequestValidator : AbstractValidator<AccountAddressesAddOrChangeRequest>
{
    private AccountAddressesAddOrChangeRequestValidator()
    {
    }

    public static FluentValidation.Results.ValidationResult ValidateRequest(AccountAddressesAddOrChangeRequest request)
        => new AccountAddressesAddOrChangeRequestValidator().Validate(request);
}
