using DevMail.Data;
using DevMail.Email;
using DevMail.Users.Entities;
using Microsoft.EntityFrameworkCore;

namespace DevMail.EmailJob;

public class EmailJobProcessor(AppDbContext db, IEmailNotifier notifier, TimeProvider time)
{
    // Returning means the job is handled; throwing means it must be retried.
    public async Task ProcessAsync(EmailJobModel job, CancellationToken ct)
    {
        var sender = await FindSenderAsync(job.SenderId, ct);
        if (sender is null) return; // CC4

        var email = await FindEmailAsync(job.EmailId, ct);

        // CC2: this job already wrote the row, only the notice may have been lost.
        if (email?.LastJobId == job.Id)
        {
            await NotifyAsync(email, ct);
            return;
        }

        if (email is null && job.IsDraft) return;              // EX4: the draft was deleted
        if (email?.StatusEnum == EmailStatusEnum.Sent) return; // DS2: another job sent it

        email ??= AddEmail(job.EmailId);

        var addresses = job.Payload.Recipients;
        var userIds = await FindUserIdsAsync(addresses, ct);
        var delivered = userIds.Count == addresses.Length;     // EM4: all or nobody

        FillEmail(email, sender, job, delivered);
        SyncRecipients(email, addresses, userIds, delivered);

        await db.SaveChangesAsync(ct);
        await NotifyAsync(email, ct); // After the commit, so the client can already read it
    }

    private Task<UsersEntity?> FindSenderAsync(Guid senderId, CancellationToken ct) =>
        db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == senderId, ct);

    private Task<EmailEntity?> FindEmailAsync(Guid emailId, CancellationToken ct) =>
        db.Emails.Include(e => e.Recipients).FirstOrDefaultAsync(e => e.Id == emailId, ct);

    private EmailEntity AddEmail(Guid emailId)
    {
        var email = new EmailEntity { Id = emailId };
        db.Emails.Add(email);
        return email;
    }

    private Task<Dictionary<string, Guid>> FindUserIdsAsync(string[] addresses, CancellationToken ct) =>
        db.Users.Where(u => addresses.Contains(u.Email))
            .ToDictionaryAsync(u => u.Email, u => u.Id, ct);

    private void FillEmail(EmailEntity email, UsersEntity sender, EmailJobModel job, bool delivered)
    {
        email.SenderId = sender.Id;
        // Copied so the email keeps its sender after the account is deleted.
        email.SenderName = sender.Name;
        email.SenderEmail = sender.Email;
        // From the job, not the row: edits made after sending are discarded.
        email.Subject = job.Payload.Subject;
        email.Body = job.Payload.Body;
        email.StatusEnum = delivered ? EmailStatusEnum.Sent : EmailStatusEnum.Draft;
        email.SentAt = delivered ? time.GetUtcNow().UtcDateTime : null;
        email.LastJobId = job.Id;
    }

    private static void SyncRecipients(EmailEntity email, string[] addresses,
        Dictionary<string, Guid> userIds, bool delivered)
    {
        email.Recipients.RemoveAll(r => !addresses.Contains(r.Address));

        foreach (var address in addresses)
        {
            var recipient = email.Recipients.Find(r => r.Address == address);

            if (recipient is null)
            {
                recipient = new EmailRecipientEntity { EmailId = email.Id, Address = address };
                email.Recipients.Add(recipient);
            }

            // Linked only on delivery: the inbox is filtered by this column.
            recipient.UserId = delivered ? userIds[address] : null;
        }
    }

    private async Task NotifyAsync(EmailEntity email, CancellationToken ct)
    {
        if (email.StatusEnum == EmailStatusEnum.Draft)
        {
            await notifier.PublishAsync(email.SenderId!.Value, "draftReturned", email.Id, ct);
            return;
        }

        // A deleted account leaves UserId null.
        foreach (var userId in email.Recipients.Where(r => r.UserId != null).Select(r => r.UserId!.Value))
        {
            await notifier.PublishAsync(userId, "newEmail", email.Id, ct);
        }
    }
}
