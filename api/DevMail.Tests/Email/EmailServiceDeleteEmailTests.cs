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

public sealed class EmailServiceDeleteEmailTests(PostgresFixture postgres)
    : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private static readonly DateTime BaseDate = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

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

    // EX1

    [Fact]
    public async Task Delete_FromSent_KeepsItForTheRecipient()
    {
        var email = NewEmail(_me, [To(_ana)]);
        await Save(email);

        await Delete(email.Id, EmailBoxEnum.Sent);

        var saved = await Load(email.Id);
        Assert.NotNull(saved!.SenderDeletedAt);
        Assert.Null(saved.Recipients.Single().DeletedAt);
    }

    [Fact]
    public async Task Delete_FromInbox_KeepsItForSenderAndOtherRecipients()
    {
        var email = NewEmail(_ana, [To(_me), To(_bob)]);
        await Save(email);

        await Delete(email.Id, EmailBoxEnum.Inbox);

        var saved = await Load(email.Id);
        Assert.Null(saved!.SenderDeletedAt);
        Assert.NotNull(Recipient(saved, _me).DeletedAt);
        Assert.Null(Recipient(saved, _bob).DeletedAt);
    }

    [Fact]
    public async Task Delete_SelfSentFromSent_KeepsItInTheInbox()
    {
        var email = NewEmail(_me, [To(_me)]);
        await Save(email);

        await Delete(email.Id, EmailBoxEnum.Sent);

        var saved = await Load(email.Id);
        Assert.NotNull(saved!.SenderDeletedAt);
        Assert.Null(Recipient(saved, _me).DeletedAt);
    }

    [Fact]
    public async Task Delete_SelfSentFromInbox_KeepsItInSent()
    {
        var email = NewEmail(_me, [To(_me)]);
        await Save(email);

        await Delete(email.Id, EmailBoxEnum.Inbox);

        var saved = await Load(email.Id);
        Assert.Null(saved!.SenderDeletedAt);
        Assert.NotNull(Recipient(saved, _me).DeletedAt);
    }

    // Reading after deleting (ER1)

    [Fact]
    public async Task Delete_SelfSentFromOneBox_CanStillBeRead()
    {
        var email = NewEmail(_me, [To(_me)]);
        await Save(email);

        await Delete(email.Id, EmailBoxEnum.Sent);

        Assert.Equal(email.Id, (await Read(email.Id)).Id);
    }

    [Fact]
    public async Task Delete_SelfSentFromBothBoxes_CannotBeRead()
    {
        var email = NewEmail(_me, [To(_me)]);
        await Save(email);

        await Delete(email.Id, EmailBoxEnum.Sent);
        await Delete(email.Id, EmailBoxEnum.Inbox);

        var error = await Assert.ThrowsAsync<ValidationException>(() => Read(email.Id));
        Assert.Equal(StatusCodes.Status404NotFound.ToString(), error.Message);
    }

    // Draft (EX3, EX4)

    [Fact]
    public async Task Delete_Draft_RemovesTheEmailAndItsRecipients()
    {
        var draft = NewEmail(_me, [To(_ana)], EmailStatusEnum.Draft);
        await Save(draft);

        await Delete(draft.Id, EmailBoxEnum.Draft);

        Assert.Null(await Load(draft.Id));
        await using var db = postgres.CreateContext();
        Assert.False(await db.EmailRecipients.AnyAsync(r => r.EmailId == draft.Id));
    }

    [Fact]
    public async Task SendDraft_MarksTheJobAsDraft()
    {
        var draft = NewEmail(_me, [To(_ana)], EmailStatusEnum.Draft);
        await Save(draft);
        var queue = new CapturingQueue();

        await using var db = postgres.CreateContext();
        await new EmailService(queue, db, null!, TimeProvider.System).SendDraftAsync(_me.Id, draft.Id, "key", default);

        Assert.True(queue.Job!.IsDraft);
    }

    // Refusals (EX2)

    [Theory]
    [InlineData(EmailStatusEnum.Sent, EmailBoxEnum.Inbox)] // the sender is not a recipient
    [InlineData(EmailStatusEnum.Sent, EmailBoxEnum.Draft)] // a sent email is not a draft
    [InlineData(EmailStatusEnum.Draft, EmailBoxEnum.Sent)] // a draft was not sent
    public async Task Delete_WrongBox_IsNotFoundAndUnchanged(EmailStatusEnum status, EmailBoxEnum box)
    {
        // A draft has no delivered recipient, so its UserId is empty
        var recipient = status == EmailStatusEnum.Draft ? new EmailRecipientEntity { Address = _ana.Email } : To(_ana);
        var email = NewEmail(_me, [recipient], status);
        await Save(email);

        await AssertNotFound(email.Id, box);

        await AssertUntouched(email.Id);
    }

    [Theory]
    [InlineData(EmailStatusEnum.Sent, EmailBoxEnum.Inbox)]
    [InlineData(EmailStatusEnum.Sent, EmailBoxEnum.Sent)]
    [InlineData(EmailStatusEnum.Draft, EmailBoxEnum.Draft)]
    public async Task Delete_AnotherUsersEmail_IsNotFoundAndUnchanged(EmailStatusEnum status, EmailBoxEnum box)
    {
        var email = NewEmail(_ana, [To(_bob)], status);
        await Save(email);

        await AssertNotFound(email.Id, box);

        await AssertUntouched(email.Id);
    }

    [Theory]
    [InlineData(EmailBoxEnum.Inbox)]
    [InlineData(EmailBoxEnum.Sent)]
    [InlineData(EmailBoxEnum.Draft)]
    public async Task Delete_UnknownId_IsNotFound(EmailBoxEnum box)
    {
        await AssertNotFound(Guid.NewGuid(), box);
    }

    [Fact]
    public async Task Delete_Twice_IsNotFoundAndKeepsTheFirstDate()
    {
        var email = NewEmail(_me, [To(_ana)]);
        await Save(email);
        await Delete(email.Id, EmailBoxEnum.Sent);
        var first = (await Load(email.Id))!.SenderDeletedAt;

        await AssertNotFound(email.Id, EmailBoxEnum.Sent);

        Assert.Equal(first, (await Load(email.Id))!.SenderDeletedAt);
    }

    private sealed class CapturingQueue : IEmailQueue
    {
        public EmailJobModel? Job { get; private set; }

        public Task<EmailJobModel?> TryAdd(EmailJobModel job, CancellationToken ct)
        {
            Job = job;
            return Task.FromResult<EmailJobModel?>(null);
        }
    }

    private async Task Delete(Guid emailId, EmailBoxEnum box)
    {
        await using var db = postgres.CreateContext();
        await DeleteEmailClone.DeleteEmailAsync(db, _me.Id, emailId, box, default);
    }

    private async Task<EmailDetailDataType> Read(Guid emailId)
    {
        await using var db = postgres.CreateContext();
        return await GetOneEmailClone.GetOneEmailAsync(db, _me.Id, emailId, default);
    }

    private async Task AssertNotFound(Guid emailId, EmailBoxEnum box)
    {
        var error = await Assert.ThrowsAsync<ValidationException>(() => Delete(emailId, box));
        Assert.Equal(StatusCodes.Status404NotFound.ToString(), error.Message);
    }

    private async Task AssertUntouched(Guid emailId)
    {
        var saved = await Load(emailId);
        Assert.NotNull(saved);
        Assert.Null(saved.SenderDeletedAt);
        Assert.All(saved.Recipients, r => Assert.Null(r.DeletedAt));
    }

    private async Task<EmailEntity?> Load(Guid emailId)
    {
        await using var db = postgres.CreateContext();
        return await db.Emails.Include(e => e.Recipients).SingleOrDefaultAsync(e => e.Id == emailId);
    }

    private async Task Save(EmailEntity email)
    {
        await using var db = postgres.CreateContext();
        db.Add(email);
        await db.SaveChangesAsync();
    }

    private static EmailRecipientEntity Recipient(EmailEntity email, UsersEntity user) =>
        email.Recipients.Single(r => r.UserId == user.Id);

    private static EmailEntity NewEmail(UsersEntity sender, List<EmailRecipientEntity> recipients,
        EmailStatusEnum status = EmailStatusEnum.Sent) => new()
    {
        Id = Guid.NewGuid(),
        SenderId = sender.Id,
        SenderEmail = sender.Email,
        SenderName = sender.Name,
        Subject = "Subject",
        Body = "Body",
        StatusEnum = status,
        LastJobId = Guid.NewGuid(),
        CreatedAt = BaseDate,
        SentAt = status == EmailStatusEnum.Sent ? BaseDate.AddMinutes(1) : null,
        Recipients = recipients
    };

    private static EmailRecipientEntity To(UsersEntity user) => new() { Address = user.Email, UserId = user.Id };

    private static UsersEntity NewUser(string name) =>
        new() { Email = $"{name}@devmail.test", Name = name, Password = "hash" };
}
