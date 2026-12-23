using FluentValidation;

namespace DevMail.Auth.DTOs;

public record ChangePasswordDTO(string NewPassword, string Password);

public class ChangePasswordValidator : AbstractValidator<ChangePasswordDTO>
{
    public ChangePasswordValidator()
    {
        RuleFor(x => x.NewPassword)
            .MinimumLength(8)
            .MaximumLength(50)
            .NotEmpty();
        RuleFor(x => x.Password)
            .MinimumLength(8)
            .MaximumLength(50)
            .NotEmpty();
    }
}