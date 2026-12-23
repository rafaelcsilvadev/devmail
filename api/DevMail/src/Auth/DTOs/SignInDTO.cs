using FluentValidation;

namespace DevMail.Auth.DTOs;

public record SignInDTO(string Email, string Password);

public class SignInValidator : AbstractValidator<SignInDTO>
{
    public SignInValidator()
    {
        RuleFor(x => x.Email)
            .EmailAddress()
            .NotEmpty()
            .MaximumLength(50)
            .Must(value => value is null || !value.Contains('\0'))
            .WithMessage("Email contains invalid characters.");
        RuleFor(x => x.Password)
            .MinimumLength(8)
            .MaximumLength(50)
            .NotEmpty();
    }
}