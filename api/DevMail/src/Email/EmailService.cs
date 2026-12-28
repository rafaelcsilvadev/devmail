using System.Security.Cryptography;
using System.Text.Json;
using DevMail.Data;
using DevMail.Email.Enum;
using DevMail.Email.DataType;
using DevMail.EmailJob;
using DevMail.Share.Utils;
using FluentValidation;
using Microsoft.EntityFrameworkCore;

namespace DevMail.Email;

public interface IEmailService
{
    Task<Guid?> SendEmailAsync(string[] to, string idempotencyKey, Guid userId, string subject, string body,
        CancellationToken ct);

    Task<EmailPageDataType> GetEmailsAsync(Guid userId, EmailBoxEnum emailBox, EmailCursorDataType? cursor, int? limit,
        CancellationToken ct);

    Task<EmailEntity> GetOneEmailAsync(Guid userId, Guid emailId, CancellationToken ct);
    Task<bool> UpdateDraftAsync(string[] to, Guid userId, Guid emailId, string body, CancellationToken ct);
    Task<bool> SendDraftAsync(string[] to, Guid userId, Guid emailId, string body, CancellationToken ct);
    Task<bool> DeleteEmailAsync(Guid userId, Guid emailId, CancellationToken ct);
    Task EmailStreamAsync(CancellationToken ct);
}

public class EmailService(IEmailQueue queue, AppDbContext db) : IEmailService
{
    public async Task<Guid?> SendEmailAsync(string[] to, string idempotencyKey, Guid userId, string subject,
        string body,
        CancellationToken ct)
    {
        var recipients = to.Select(address => address.EmailNormalize())
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToArray();

        var payload = new EmailPayload(subject, body, recipients);
        var requestHash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(payload)));

        var job = new EmailJobModel
        {
            Id = Guid.NewGuid(),
            EmailId = Guid.NewGuid(),
            SenderId = userId,
            IdempotencyKey = idempotencyKey,
            RequestHash = requestHash,
            Payload = payload,
        };

        var existing = await queue.TryAdd(job, ct);

        if (existing is null)
        {
            return job.EmailId;
        }

        if (existing.RequestHash == requestHash)
        {
            return existing.EmailId;
        }

        return null;
    }

    public async Task<EmailPageDataType> GetEmailsAsync(Guid userId, EmailBoxEnum box, EmailCursorDataType? cursor,
        int? limit, CancellationToken ct)
    {
        const int defaultPageSize = 10;
        const int maxPageSize = 50;
        var drafts = box == EmailBoxEnum.Draft;

        if (limit.HasValue && (limit.Value > maxPageSize || limit.Value < 1))
        {
            throw new ValidationException(StatusCodes.Status400BadRequest.ToString());
        }

        var size = Math.Clamp(limit ?? defaultPageSize, 1, maxPageSize);

        IQueryable<EmailEntity> query;

        // Ownership Filter
        switch (box)
        {
            case EmailBoxEnum.Inbox:
                query = db.Emails.Where(e =>
                    e.StatusEnum == EmailStatusEnum.Sent &&
                    e.Recipients.Any(r => r.UserId == userId && r.DeletedAt == null));
                break;
            case EmailBoxEnum.Sent:
                query = db.Emails.Where(e =>
                    e.StatusEnum == EmailStatusEnum.Sent && e.SenderId == userId && e.SenderDeletedAt == null);
                break;
            case EmailBoxEnum.Draft:
                query = db.Emails.Where(e =>
                    e.StatusEnum == EmailStatusEnum.Draft && e.SenderId == userId && e.SenderDeletedAt == null);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(box));
        }

        // Keyset: only rows after the cursor
        if (cursor is not null)
        {
            if (drafts)
            {
                query = query.Where(e => EF.Functions.LessThan(ValueTuple.Create(e.CreatedAt, e.Id),
                    ValueTuple.Create(cursor.Date, cursor.Id)));
            }
            else
            {
                query = query.Where(e => EF.Functions.LessThan(ValueTuple.Create(e.SentAt!.Value, e.Id),
                    ValueTuple.Create(cursor.Date, cursor.Id)));
            }
        }

        IOrderedQueryable<EmailEntity> ordered;

        // Order
        if (drafts)
        {
            ordered = query.OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id);
        }
        else
        {
            ordered = query.OrderByDescending(e => e.SentAt).ThenByDescending(e => e.Id);
        }

        //Project, fetching one extra row
        var items = await ordered.Take(size + 1).Select(e =>
            new EmailSummaryDataType(
                e.Id, e.SenderName,
                e.SenderEmail,
                e.Recipients.Select(r => r.Address).ToList(),
                e.Subject,
                drafts ? e.CreatedAt : e.SentAt!.Value,
                box != EmailBoxEnum.Inbox || e.Recipients.Any(r => r.UserId == userId && r.ReadAt != null)
                )).ToListAsync(ct);

        // Next cursor
        if (items.Count <= size)
        {
            return new EmailPageDataType(items, null);
        }

        items.RemoveAt(size);
        var last = items[^1];

        return new EmailPageDataType(items, new EmailCursorDataType(last.Date, last.Id));
    }
}