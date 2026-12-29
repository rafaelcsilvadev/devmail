using DevMail.Email;
using DevMail.EmailJob;
using DevMail.Tests.Auth;
using DevMail.Users.Entities;
using Microsoft.EntityFrameworkCore;

namespace DevMail.Tests.Email;

public sealed class EmailJobProcessorTests(PostgresFixture postgres)
    : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const string NewEmail = "newEmail";
    private const string DraftReturned = "draftReturned";
    private const string Unknown = "ghost@devmail.com";

    private readonly FakeNotifier _notifier = new();

    private UsersEntity _me = null!;
    private UsersEntity _ana = null!;
    private UsersEntity _bob = null!;

    public async Task InitializeAsync()
    {
        await using var db = postgres.CreateContext();
        await db.Emails.ExecuteDeleteAsync();
        await db.Users.ExecuteDeleteAsync();

        _me = NewUser("me");
        _ana = NewUser("ana");
        _bob = NewUser("bob");
        db.AddRange(_me, _ana, _bob);
        await db.SaveChangesAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Process_AllRecipientsExist_StoresAsSentAndNotifiesEach()
    {
        var job = NewJob([_ana.Email, _bob.Email]);

        await Process(job);

        var email = await Load(job.EmailId);
        Assert.Equal((EmailStatusEnum.Sent, job.Id), (email.StatusEnum, email.LastJobId));
        Assert.Equal((_me.Id, _me.Name, _me.Email), (email.SenderId!.Value, email.SenderName, email.SenderEmail));
        Assert.Equal(("Subject", "Body"), (email.Subject, email.Body));
        Assert.NotNull(email.SentAt);
        Assert.Equal([_ana.Id, _bob.Id], email.Recipients.OrderBy(r => r.Address).Select(r => r.UserId!.Value));
        Assert.Equal(
            new[] { (_ana.Id, NewEmail, job.EmailId), (_bob.Id, NewEmail, job.EmailId) }.Order(),
            _notifier.Notices.Order());
    }

    [Fact]
    public async Task Process_UnknownRecipient_StoresAsDraftAndNotifiesOnlyTheSender()
    {
        var job = NewJob([_ana.Email, Unknown]);

        await Process(job);

        var email = await Load(job.EmailId);
        Assert.Equal(EmailStatusEnum.Draft, email.StatusEnum);
        Assert.Null(email.SentAt);
        Assert.Equal(2, email.Recipients.Count);
        Assert.All(email.Recipients, r => Assert.Null(r.UserId));
        Assert.Equal([(_me.Id, DraftReturned, job.EmailId)], _notifier.Notices);
    }

    [Fact]
    public async Task Process_SenderDeleted_DoesNothing()
    {
        var job = NewJob([_ana.Email], senderId: Guid.NewGuid());

        await Process(job);

        await AssertNoEmail(job.EmailId);
    }

    [Fact]
    public async Task Process_DeletedDraft_DoesNothing()
    {
        var job = NewJob([_ana.Email], isDraft: true);

        await Process(job);

        await AssertNoEmail(job.EmailId);
    }

    [Fact]
    public async Task Process_EditedDraft_SendsTheJobContent()
    {
        var draft = await SaveDraft(_bob.Email, Unknown);
        var job = NewJob([_ana.Email], emailId: draft.Id, isDraft: true);

        await Process(job);

        var email = await Load(draft.Id);
        Assert.Equal((EmailStatusEnum.Sent, "Subject", "Body"), (email.StatusEnum, email.Subject, email.Body));
        var recipient = Assert.Single(email.Recipients);
        Assert.Equal((_ana.Email, _ana.Id), (recipient.Address, recipient.UserId!.Value));
    }

    [Fact]
    public async Task Process_RedeliveredJob_ChangesNothingAndNotifiesAgain()
    {
        var job = NewJob([_ana.Email]);
        await Process(job);
        var sentAt = (await Load(job.EmailId)).SentAt;
        _notifier.Notices.Clear();

        await Process(job);

        Assert.Equal(sentAt, (await Load(job.EmailId)).SentAt);
        Assert.Equal([(_ana.Id, NewEmail, job.EmailId)], _notifier.Notices);
    }

    [Fact]
    public async Task Process_SecondJobForASentEmail_IsDiscarded()
    {
        var first = NewJob([_ana.Email]);
        await Process(first);
        _notifier.Notices.Clear();

        await Process(NewJob([_bob.Email], emailId: first.EmailId, isDraft: true));

        var email = await Load(first.EmailId);
        Assert.Equal(first.Id, email.LastJobId);
        Assert.Equal(_ana.Email, Assert.Single(email.Recipients).Address);
        Assert.Empty(_notifier.Notices);
    }

    private async Task Process(EmailJobModel job)
    {
        await using var db = postgres.CreateContext();
        await new EmailJobProcessor(db, _notifier, TimeProvider.System).ProcessAsync(job, default);
    }

    private async Task<EmailEntity> Load(Guid emailId)
    {
        await using var db = postgres.CreateContext();
        return await db.Emails.Include(e => e.Recipients).SingleAsync(e => e.Id == emailId);
    }

    private async Task AssertNoEmail(Guid emailId)
    {
        await using var db = postgres.CreateContext();
        Assert.False(await db.Emails.AnyAsync(e => e.Id == emailId));
        Assert.Empty(_notifier.Notices);
    }

    private async Task<EmailEntity> SaveDraft(params string[] addresses)
    {
        var draft = new EmailEntity
        {
            Id = Guid.NewGuid(),
            SenderId = _me.Id,
            SenderName = _me.Name,
            SenderEmail = _me.Email,
            Subject = "Old subject",
            Body = "Old body",
            StatusEnum = EmailStatusEnum.Draft,
        };
        draft.Recipients.AddRange(addresses.Select(address =>
            new EmailRecipientEntity { EmailId = draft.Id, Address = address }));

        await using var db = postgres.CreateContext();
        db.Add(draft);
        await db.SaveChangesAsync();
        return draft;
    }

    private EmailJobModel NewJob(string[] recipients, Guid? emailId = null, Guid? senderId = null,
        bool isDraft = false) => new()
    {
        Id = Guid.NewGuid(),
        EmailId = emailId ?? Guid.NewGuid(),
        SenderId = senderId ?? _me.Id,
        IdempotencyKey = Guid.NewGuid().ToString(),
        RequestHash = "hash",
        Payload = new EmailPayload("Subject", "Body", recipients),
        IsDraft = isDraft,
    };

    private static UsersEntity NewUser(string name) => new()
    {
        Id = Guid.NewGuid(),
        Email = $"{name}@devmail.com",
        Password = "hash",
        Name = name,
    };

    private sealed class FakeNotifier : IEmailNotifier
    {
        public List<(Guid UserId, string Type, Guid EmailId)> Notices { get; } = [];

        public Task PublishAsync(Guid userId, string type, Guid emailId, CancellationToken ct)
        {
            Notices.Add((userId, type, emailId));
            return Task.CompletedTask;
        }
    }
}
