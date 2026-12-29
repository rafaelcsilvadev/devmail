using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using DevMail.Data;
using DevMail.Email.Enum;
using DevMail.Email.DataType;
using DevMail.EmailJob;
using DevMail.Share.Utils;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using StackExchange.Redis;

namespace DevMail.Email;

public interface IEmailService
{
    Task<EmailSendDataType> SendEmailAsync(string[] to, string idempotencyKey, Guid userId, string subject, string body,
        CancellationToken ct);

    Task<EmailPageDataType> GetEmailsAsync(Guid userId, EmailBoxEnum emailBox, EmailCursorDataType? cursor, int? limit,
        CancellationToken ct);

    Task<EmailDetailDataType> GetOneEmailAsync(Guid userId, Guid emailId, CancellationToken ct);
    Task UpdateDraftAsync(string[] to, Guid userId, Guid emailId, string subject, string body, CancellationToken ct);
    Task<EmailSendDataType> SendDraftAsync(Guid userId, Guid emailId, string idempotencyKey, CancellationToken ct);
    Task DeleteEmailAsync(Guid userId, Guid emailId, EmailBoxEnum box, CancellationToken ct);
    IAsyncEnumerable<SseItem<EmailNoticeDataType?>> EmailStreamAsync(Guid userId, DateTimeOffset expiresAt,
        CancellationToken ct);
}

public class EmailService(IEmailQueue queue, AppDbContext db, IConnectionMultiplexer redis, TimeProvider time)
    : IEmailService
{
    private static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(15);

    private static string Hash(EmailPayload payload, Guid? draftId = null) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { draftId, payload })));

    private async Task<EmailSendDataType> Enqueue(Guid userId, Guid emailId, string idempotencyKey,
        string requestHash, EmailPayload payload, CancellationToken ct, bool isDraft = false)
    {
        var job = new EmailJobModel
        {
            Id = Guid.NewGuid(),
            EmailId = emailId,
            SenderId = userId,
            IdempotencyKey = idempotencyKey,
            RequestHash = requestHash,
            Payload = payload,
            IsDraft = isDraft,
        };

        var existing = await queue.TryAdd(job, ct);

        if (existing is null)
        {
            return new EmailSendDataType(job.EmailId, EmailSendStatusEnum.Queued);
        }

        if (existing.RequestHash == requestHash)
        {
            return new EmailSendDataType(existing.EmailId, EmailSendStatusEnum.AlreadyQueued);
        }

        return new EmailSendDataType(null, EmailSendStatusEnum.KeyConflict);
    }

    public async Task<EmailSendDataType> SendEmailAsync(string[] to, string idempotencyKey, Guid userId, string subject,
        string body,
        CancellationToken ct)
    {
        var recipients = to.Select(address => address.EmailNormalize())
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToArray();

        var payload = new EmailPayload(subject, body, recipients);
        return await Enqueue(userId, Guid.NewGuid(), idempotencyKey, Hash(payload), payload, ct);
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
                e.Id,
                e.SenderName,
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

    public async Task<EmailDetailDataType> GetOneEmailAsync(Guid userId, Guid emailId, CancellationToken ct)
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

    public async Task UpdateDraftAsync(string[] to, Guid userId, Guid emailId, string subject, string body,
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

    public async Task<EmailSendDataType> SendDraftAsync(Guid userId, Guid emailId, string idempotencyKey,
        CancellationToken ct)
    {
        var draft = await db.Emails
            .AsNoTracking()
            .Include(e => e.Recipients)
            .FirstOrDefaultAsync(e => e.Id == emailId && e.SenderId == userId && e.SenderDeletedAt == null, ct);

        if (draft is null)
        {
            throw new ValidationException(StatusCodes.Status404NotFound.ToString()); // DS1
        }

        var recipients = draft.Recipients.Select(r => r.Address).Order(StringComparer.Ordinal).ToArray();
        var payload = new EmailPayload(draft.Subject, draft.Body, recipients);
        return await Enqueue(userId, draft.Id, idempotencyKey, Hash(payload, draft.Id), payload, ct, isDraft: true);
    }

    public async Task DeleteEmailAsync(Guid userId, Guid emailId, EmailBoxEnum box, CancellationToken ct)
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

    public async IAsyncEnumerable<SseItem<EmailNoticeDataType?>> EmailStreamAsync(Guid userId,
        DateTimeOffset expiresAt, [EnumeratorCancellation] CancellationToken ct)
    {
        var remaining = expiresAt - time.GetUtcNow();
        if (remaining <= TimeSpan.Zero) yield break;

        // ST3: the stream never outlives the token.
        using var expiry = new CancellationTokenSource(remaining, time);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, expiry.Token);

        // ST1: the channel comes only from the token subject.
        var channel = await redis.GetSubscriber().SubscribeAsync(RedisEmailNotifier.Channel(userId));

        try
        {
            // Sent right after subscribing, so the client can reload the list without missing a notice.
            yield return new SseItem<EmailNoticeDataType?>(null, "ping");

            while (!lifetime.IsCancellationRequested)
            {
                using var heartbeat = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                heartbeat.CancelAfter(KeepAlive);
                SseItem<EmailNoticeDataType?> item;

                try
                {
                    var message = await channel.ReadAsync(heartbeat.Token);
                    var notice = JsonSerializer.Deserialize<EmailNoticeDataType>(message.Message.ToString(),
                        JsonSerializerOptions.Web)!;
                    item = new SseItem<EmailNoticeDataType?>(notice, notice.Type);
                }
                catch (OperationCanceledException) when (!lifetime.IsCancellationRequested)
                {
                    item = new SseItem<EmailNoticeDataType?>(null, "ping");
                }
                catch (OperationCanceledException)
                {
                    yield break;
                }

                yield return item;
            }
        }
        finally
        {
            await channel.UnsubscribeAsync();
        }
    }
}