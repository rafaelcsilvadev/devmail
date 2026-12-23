using FluentValidation;

namespace DevMail.Auth.DTOs;

public record SignUpDTO(string Email, string Password, string Name);

public class SignUpValidator : AbstractValidator<SignUpDTO>
{
    public SignUpValidator()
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
        RuleFor(x => x.Name)
            .MaximumLength(50)
            .NotEmpty()
            .Must(value => value is null || !value.Contains('\0'))
            .WithMessage("Name contains invalid characters.");;
    }
}