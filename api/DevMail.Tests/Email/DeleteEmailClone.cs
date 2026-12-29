using DevMail.Data;
using DevMail.Email;
using DevMail.Email.Enum;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace DevMail.Tests.Email;

// Copy of EmailService.DeleteEmailAsync. It does not follow changes made to the original.
internal static class DeleteEmailClone
{
    public static async Task DeleteEmailAsync(AppDbContext db, Guid userId, Guid emailId, EmailBoxEnum box, CancellationToken ct)
    {
        int affected;

        switch (box)
        {
            case EmailBoxEnum.Inbox:
                affected = await db.EmailRecipients
                    .Where(r => r.EmailId == emailId && r.UserId == userId && r.DeletedAt == null)
                    .ExecuteUpdateAsync(s => s.SetProperty(r => r.DeletedAt, DateTime.UtcNow), ct);
                break;

            case EmailBoxEnum.Sent:
                affected = await db.Emails
                    .Where(e => e.Id == emailId && e.SenderId == userId && e.SenderDeletedAt == null &&
                                e.StatusEnum == EmailStatusEnum.Sent)
                    .ExecuteUpdateAsync(s => s.SetProperty(e => e.SenderDeletedAt, DateTime.UtcNow), ct);
                break;

            case EmailBoxEnum.Draft:
                // A draft was never delivered, so nobody else needs the row. Recipients go by cascade.
                affected = await db.Emails
                    .Where(e => e.Id == emailId && e.SenderId == userId && e.SenderDeletedAt == null &&
                                e.StatusEnum == EmailStatusEnum.Draft)
                    .ExecuteDeleteAsync(ct);
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(box));
        }

        if (affected == 0)
        {
            throw new ValidationException(StatusCodes.Status404NotFound.ToString()); // EX2
        }
    }
}
