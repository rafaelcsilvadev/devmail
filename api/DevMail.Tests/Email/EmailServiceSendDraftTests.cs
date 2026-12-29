using DevMail.Email;
using DevMail.Email.DataType;
using DevMail.Email.Enum;
using DevMail.EmailJob;
using DevMail.Tests.Auth;
using DevMail.Users.Entities;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace DevMail.Tests.Email;

public sealed class EmailServiceSendDraftTests(PostgresFixture postgres)
    : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const string Key = "key-1";
    private static readonly DateTime BaseDate = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly FakeQueue _queue = new();

    private UsersEntity _me = null!;
    private UsersEntity _ana = null!;
    private UsersEntity _bob = null!;

    public async Task InitializeAsync()
    {
        await using var db = postgres.CreateContext();
        await db.Set<EmailEntity>().ExecuteDeleteAsync();
        await db.Users.ExecuteDeleteAsync();

        _me = NewUser("me");
        _ana = NewUser("ana");
        _bob = NewUser("bob");
        db.AddRange(_me, _ana, _bob);
        await db.SaveChangesAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    // Job

    [Fact]
    public async Task SendDraft_Owner_QueuesTheDraftContent()
    {
        var draft = NewDraft(_me, _bob, _ana);
        await Save(draft);

        var result = await Send(draft.Id);

        Assert.Equal(Queued(draft.Id), result);
        var job = Assert.Single(_queue.Jobs);
        Assert.Equal((draft.Id, _me.Id, Key, "queued"), (job.EmailId, job.SenderId, job.IdempotencyKey, job.Status));
        Assert.Equal(("Subject", "Body"), (job.Payload.Subject, job.Payload.Body));
        Assert.Equal([_ana.Email, _bob.Email], job.Payload.Recipients);
    }

    [Fact]
    public async Task SendDraft_Owner_LeavesTheEmailAsDraft()
    {
        var draft = NewDraft(_me, _ana);
        await Save(draft);

        await Send(draft.Id);

        await using var db = postgres.CreateContext();
        var saved = await db.Emails.SingleAsync(e => e.Id == draft.Id);
        Assert.Equal(EmailStatusEnum.Draft, saved.StatusEnum);
        Assert.Null(saved.SentAt);
    }

    // Idempotency (EM6, EM7)

    [Fact]
    public async Task SendDraft_SameKeyRepeated_ReturnsTheSameIdAndQueuesOnce()
    {
        var draft = NewDraft(_me, _ana);
        await Save(draft);

        var first = await Send(draft.Id);
        var second = await Send(draft.Id);

        Assert.Equal((Queued(draft.Id), AlreadyQueued(draft.Id)), (first, second));
        Assert.Single(_queue.Jobs);
    }

    [Fact]
    public async Task SendDraft_SameKeyAfterTheDraftChanged_IsRefused()
    {
        var draft = NewDraft(_me, _ana);
        await Save(draft);
        await Send(draft.Id);
        await using (var db = postgres.CreateContext())
        {
            await db.Emails.Where(e => e.Id == draft.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.Body, "Edited"));
        }

        var result = await Send(draft.Id);

        Assert.Equal(Conflict, result);
        Assert.Single(_queue.Jobs);
    }

    [Fact]
    public async Task SendDraft_SameKeyForAnotherDraftWithEqualContent_IsRefused()
    {
        var first = NewDraft(_me, _ana);
        var second = NewDraft(_me, _ana);
        await Save(first, second);
        await Send(first.Id);

        var result = await Send(second.Id);

        Assert.Equal(Conflict, result);
        Assert.Single(_queue.Jobs);
    }

    [Fact]
    public async Task SendDraft_KeyUsedByNewEmailWithEqualContent_IsRefused()
    {
        var draft = NewDraft(_me, _ana);
        await Save(draft);
        await using (var db = postgres.CreateContext())
        {
            await new EmailService(_queue, db, null!, TimeProvider.System)
                .SendEmailAsync([_ana.Email], Key, _me.Id, "Subject", "Body", default);
        }

        var result = await Send(draft.Id);

        Assert.Equal(Conflict, result);
        Assert.Single(_queue.Jobs);
    }

    [Fact]
    public async Task SendDraft_SameKeyFromAnotherUser_IsAccepted()
    {
        var mine = NewDraft(_me, _bob);
        var theirs = NewDraft(_ana, _bob);
        await Save(mine, theirs);
        await Send(mine.Id);

        var result = await Send(theirs.Id, userId: _ana.Id);

        Assert.Equal(Queued(theirs.Id), result);
        Assert.Equal(2, _queue.Jobs.Count);
    }

    // Sent twice (DS2): the service queues, the worker only applies a job to a row still draft

    [Fact]
    public async Task SendDraft_TwiceWithDifferentKeys_QueuesBothForTheSameEmail()
    {
        var draft = NewDraft(_me, _ana);
        await Save(draft);

        await Send(draft.Id);
        await Send(draft.Id, "key-2");

        Assert.Equal([draft.Id, draft.Id], _queue.Jobs.Select(j => j.EmailId));
    }

    [Fact]
    public async Task SendDraft_AlreadySent_IsAccepted()
    {
        var email = NewDraft(_me, _ana);
        email.StatusEnum = EmailStatusEnum.Sent;
        email.SentAt = BaseDate;
        await Save(email);

        var result = await Send(email.Id);

        Assert.Equal(Queued(email.Id), result);
    }

    [Fact]
    public async Task SendDraft_RetryAfterDelivery_ReturnsTheSameId()
    {
        var draft = NewDraft(_me, _ana);
        await Save(draft);
        await Send(draft.Id);
        await using (var db = postgres.CreateContext())
        {
            await db.Emails.Where(e => e.Id == draft.Id).ExecuteUpdateAsync(s => s
                .SetProperty(e => e.StatusEnum, EmailStatusEnum.Sent)
                .SetProperty(e => e.SentAt, BaseDate));
        }

        var result = await Send(draft.Id);

        Assert.Equal(AlreadyQueued(draft.Id), result);
        Assert.Single(_queue.Jobs);
    }

    // Access (DS1)

    [Fact]
    public async Task SendDraft_UnknownId_IsNotFound()
    {
        await AssertNotFound(Guid.NewGuid());
    }

    [Fact]
    public async Task SendDraft_AnotherUsersDraft_IsNotFound()
    {
        var draft = NewDraft(_ana, _me);
        await Save(draft);

        await AssertNotFound(draft.Id);
    }

    [Fact]
    public async Task SendDraft_DeletedBySender_IsNotFound()
    {
        var draft = NewDraft(_me, _ana);
        draft.SenderDeletedAt = BaseDate;
        await Save(draft);

        await AssertNotFound(draft.Id);
    }

    private static EmailSendDataType Queued(Guid id) => new(id, EmailSendStatusEnum.Queued);

    private static EmailSendDataType AlreadyQueued(Guid id) => new(id, EmailSendStatusEnum.AlreadyQueued);

    private static EmailSendDataType Conflict => new(null, EmailSendStatusEnum.KeyConflict);

    private async Task<EmailSendDataType> Send(Guid emailId, string key = Key, Guid? userId = null)
    {
        await using var db = postgres.CreateContext();
        return await new EmailService(_queue, db, null!, TimeProvider.System).SendDraftAsync(userId ?? _me.Id, emailId, key, default);
    }

    private async Task AssertNotFound(Guid emailId)
    {
        var error = await Assert.ThrowsAsync<ValidationException>(() => Send(emailId));
        Assert.Equal(StatusCodes.Status404NotFound.ToString(), error.Message);
        Assert.Empty(_queue.Jobs);
    }

    private async Task Save(params EmailEntity[] emails)
    {
        await using var db = postgres.CreateContext();
        db.AddRange(emails);
        await db.SaveChangesAsync();
    }

    private static EmailEntity NewDraft(UsersEntity sender, params UsersEntity[] recipients) => new()
    {
        Id = Guid.NewGuid(),
        SenderId = sender.Id,
        SenderEmail = sender.Email,
        SenderName = sender.Name,
        Subject = "Subject",
        Body = "Body",
        StatusEnum = EmailStatusEnum.Draft,
        LastJobId = Guid.NewGuid(),
        CreatedAt = BaseDate,
        Recipients = recipients.Select(r => new EmailRecipientEntity { Address = r.Email }).ToList()
    };

    private static UsersEntity NewUser(string name) =>
        new() { Email = $"{name}@devmail.test", Name = name, Password = "hash" };

    // Same contract as EmailQueue: one job per sender and key, the stored one is returned on a repeat
    private sealed class FakeQueue : IEmailQueue
    {
        public List<EmailJobModel> Jobs { get; } = [];

        public Task<EmailJobModel?> TryAdd(EmailJobModel job, CancellationToken ct)
        {
            var existing = Jobs.SingleOrDefault(j =>
                j.SenderId == job.SenderId && j.IdempotencyKey == job.IdempotencyKey);

            if (existing is null)
            {
                Jobs.Add(job);
            }

            return Task.FromResult(existing);
        }
    }
}
