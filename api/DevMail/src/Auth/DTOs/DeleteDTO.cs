using FluentValidation;

namespace DevMail.Auth.DTOs;

public record DeleteDTO(string Password);

public class DeleteValidator : AbstractValidator<DeleteDTO>
{
    public DeleteValidator()
    {
        RuleFor(x => x.Password)
            .MinimumLength(8)
            .MaximumLength(50)
            .NotEmpty();
    }
}