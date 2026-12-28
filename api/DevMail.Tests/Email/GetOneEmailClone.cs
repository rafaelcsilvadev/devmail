using DevMail.Data;
using DevMail.Email;
using DevMail.Email.DataType;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace DevMail.Tests.Email;

// Copy of EmailService.GetOneEmailAsync. It does not follow changes made to the original.
internal static class GetOneEmailClone
{
    public static async Task<EmailDetailDataType> GetOneEmailAsync(AppDbContext db, Guid userId, Guid emailId, CancellationToken ct)
    {
        var email = await db.Emails
            .Where(e => e.Id == emailId &&
                        ((e.SenderId == userId && e.SenderDeletedAt == null) ||
                         (e.StatusEnum == EmailStatusEnum.Sent &&
                          e.Recipients.Any(r => r.UserId == userId && r.DeletedAt == null))))
            .Select(e => new EmailDetailDataType(
                e.Id,
                e.SenderName,
                e.SenderEmail,
                e.Recipients.Select(r => r.Address).Order().ToList(),
                e.Subject,
                e.Body,
                e.StatusEnum,
                e.SentAt ?? e.CreatedAt))
            .FirstOrDefaultAsync(ct);

        if (email is null)
        {
            throw new ValidationException(StatusCodes.Status404NotFound.ToString());
        }

        await db.EmailRecipients
            .Where(r => r.EmailId == emailId && r.UserId == userId && r.ReadAt == null && r.DeletedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.ReadAt, DateTime.UtcNow), ct);

        return email;
    }
}
