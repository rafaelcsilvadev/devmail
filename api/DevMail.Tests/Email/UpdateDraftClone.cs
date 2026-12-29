using DevMail.Data;
using DevMail.Email;
using DevMail.Share.Utils;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace DevMail.Tests.Email;

// Copy of EmailService.UpdateDraftAsync. It does not follow changes made to the original.
internal static class UpdateDraftClone
{
    public static async Task UpdateDraftAsync(AppDbContext db, string[] to, Guid userId, Guid emailId, string subject, string body,
        CancellationToken ct)
    {
        var recipients = to.Select(address => address.EmailNormalize())
            .Distinct()
            .ToArray();

        var owned = db.Emails.Where(e => e.Id == emailId && e.SenderId == userId && e.SenderDeletedAt == null);

        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        var updated = await owned
            .Where(e => e.StatusEnum == EmailStatusEnum.Draft)
            .ExecuteUpdateAsync(s => s
                .SetProperty(e => e.Subject, subject)
                .SetProperty(e => e.Body, body), ct);

        if (updated == 0)
        {
            var status = await owned.AnyAsync(ct)
                ? StatusCodes.Status409Conflict
                : StatusCodes.Status404NotFound;

            throw new ValidationException(status.ToString());
        }

        var current = await db.EmailRecipients
            .Where(r => r.EmailId == emailId)
            .ToListAsync(ct);

        db.EmailRecipients.RemoveRange(current.Where(r => !recipients.Contains(r.Address)));
        db.EmailRecipients.AddRange(recipients
            .Except(current.Select(r => r.Address))
            .Select(address => new EmailRecipientEntity { EmailId = emailId, Address = address }));

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }
}
