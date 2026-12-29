using FluentValidation;

namespace DevMail.Email.DTOs;

public record SendEmailDTO(string[] To, string Subject, string Body);

public class SendEmailValidator : AbstractValidator<SendEmailDTO>
{
    public SendEmailValidator()
    {
        RuleFor(x => x.To)
            .NotEmpty()
            .Must(to => to is null || to.Length <= 50)
            .WithMessage("No more than 50 recipients are allowed.");
        RuleForEach(x => x.To)
            .NotEmpty()
            .EmailAddress()
            .MaximumLength(50)
            .Must(value => value is null || !value.Contains('\0'))
            .WithMessage("Recipient contains invalid characters.");
        RuleFor(x => x.Subject)
            .NotEmpty()
            .MaximumLength(200)
            .Must(value => value is null || !value.Contains('\0'))
            .WithMessage("Subject contains invalid characters.");
        RuleFor(x => x.Body)
            .NotEmpty()
            .MaximumLength(10000)
            .Must(value => value is null || !value.Contains('\0'))
            .WithMessage("Body contains invalid characters.");
    }
}
