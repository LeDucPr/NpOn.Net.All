using System.Text.RegularExpressions;
using Controllers.NpOn.SSO.Requests;
using FluentValidation;

namespace Controllers.NpOn.SSO.Validators;

public sealed partial class AccountSignupRequestValidator : AbstractValidator<AccountSignupRequest>
{
    private AccountSignupRequestValidator()
    {
        RuleFor(x => x.Email).NotEmpty().EmailAddress();
        RuleFor(x => x.FullName).NotEmpty();
        RuleFor(x => x.UserName).NotEmpty().Length(3, 50);
        RuleFor(x => x.Password).NotEmpty().Length(8, 50).Must(HasValidPassword);
        RuleFor(x => x.PhoneNumber).NotEmpty().Matches(@"^((\+?)|0)\d{9}$");
    }

    private static bool HasValidPassword(string pw)
    {
        if (string.IsNullOrWhiteSpace(pw))
            return false;

        return LowercaseRegex().IsMatch(pw) &&
               UppercaseRegex().IsMatch(pw) &&
               DigitRegex().IsMatch(pw) &&
               SpecialCharRegex().IsMatch(pw);
    }

    public static FluentValidation.Results.ValidationResult ValidateRequest(AccountSignupRequest request)
        => new AccountSignupRequestValidator().Validate(request);

    [GeneratedRegex("[a-z]+")]
    private static partial Regex LowercaseRegex();

    [GeneratedRegex("[A-Z]+")]
    private static partial Regex UppercaseRegex();

    [GeneratedRegex("[0-9]+")]
    private static partial Regex DigitRegex();

    [GeneratedRegex(@"[!@#$%^&*()_+=\[{\]};:<>|./?,-]")]
    private static partial Regex SpecialCharRegex();
}

public sealed class AccountLoginRequestValidator : AbstractValidator<AccountLoginRequest>
{
    private AccountLoginRequestValidator()
    {
        RuleFor(x => x.UserName).NotEmpty().Length(3, 50);
        RuleFor(x => x.Password).NotEmpty();
        RuleFor(x => x.AuthType).IsInEnum();
    }

    public static FluentValidation.Results.ValidationResult ValidateRequest(AccountLoginRequest request)
        => new AccountLoginRequestValidator().Validate(request);
}

public sealed class AccountRefreshTokenValidator : AbstractValidator<AccountRefreshTokenRequest>
{
    private AccountRefreshTokenValidator()
    {
        RuleFor(x => x.RefreshToken).NotEmpty();
    }

    public static FluentValidation.Results.ValidationResult ValidateRequest(AccountRefreshTokenRequest request)
        => new AccountRefreshTokenValidator().Validate(request);
}

public sealed class ChangeAccountPasswordRequestValidator : AbstractValidator<ChangeAccountPasswordRequest>
{
    private ChangeAccountPasswordRequestValidator()
    {
        RuleFor(x => x.AccountId).NotEmpty();
        RuleFor(x => x.NewPassword).NotEmpty().Length(8, 128);
    }

    public static FluentValidation.Results.ValidationResult ValidateRequest(ChangeAccountPasswordRequest request)
        => new ChangeAccountPasswordRequestValidator().Validate(request);
}
