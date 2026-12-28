using DevMail.Email;
using DevMail.Email.DataType;
using DevMail.Tests.Auth;
using DevMail.Users.Entities;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace DevMail.Tests.Email;

public sealed class EmailServiceGetOneEmailTests(PostgresFixture postgres)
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

    // Access (ER1)

    [Fact]
    public async Task GetOneEmail_Recipient_ReturnsEveryField()
    {
        var email = NewEmail(_ana, [To(_me), To(_bob)]);
        await Save(email);

        var result = await Get(email.Id);

        Assert.NotNull(result);
        Assert.Equal(email.Id, result.Id);
        Assert.Equal((_ana.Name, _ana.Email), (result.SenderName, result.SenderEmail));
        Assert.Equal([_bob.Email, _me.Email], result.Recipients.Order());
        Assert.Equal(("Subject", "Body"), (result.Subject, result.Body));
        Assert.Equal(EmailStatusEnum.Sent, result.Status);
        Assert.Equal(email.SentAt, result.Date);
    }

    [Theory]
    [InlineData(EmailStatusEnum.Sent)]
    [InlineData(EmailStatusEnum.Draft)]
    public async Task GetOneEmail_Sender_ReturnsTheEmail(EmailStatusEnum status)
    {
        var email = NewEmail(_me, [To(_ana)], status);
        await Save(email);

        var result = await Get(email.Id);

        Assert.NotNull(result);
        Assert.Equal(status, result.Status);
        Assert.Equal(email.SentAt ?? email.CreatedAt, result.Date);
    }

    [Fact]
    public async Task GetOneEmail_UnknownId_IsNotFound()
    {
        await Save(NewEmail(_ana, [To(_me)]));

        await AssertNotFound(Guid.NewGuid());
    }

    [Theory]
    [InlineData(EmailStatusEnum.Sent)]
    [InlineData(EmailStatusEnum.Draft)]
    public async Task GetOneEmail_NeitherSenderNorRecipient_IsNotFound(EmailStatusEnum status)
    {
        var email = NewEmail(_ana, [To(_bob)], status);
        await Save(email);

        await AssertNotFound(email.Id);
        Assert.Null(await ReadAt(email.Id, _bob));
    }

    [Fact]
    public async Task GetOneEmail_AnotherSendersDraft_IsNotFound()
    {
        var draft = NewEmail(_ana, [To(_me)], EmailStatusEnum.Draft);
        await Save(draft);

        await AssertNotFound(draft.Id);
        Assert.Null(await ReadAt(draft.Id, _me));
    }

    [Fact]
    public async Task GetOneEmail_DeletedByMeAsRecipient_IsNotFoundOnlyForMe()
    {
        var email = NewEmail(_ana, [To(_me, deletedAt: BaseDate), To(_bob)]);
        await Save(email);

        await AssertNotFound(email.Id);
        Assert.Null(await ReadAt(email.Id, _me));
        Assert.NotNull(await Get(email.Id, _bob));
        Assert.NotNull(await Get(email.Id, _ana));
    }

    [Theory]
    [InlineData(EmailStatusEnum.Sent)]
    [InlineData(EmailStatusEnum.Draft)]
    public async Task GetOneEmail_DeletedByMeAsSender_IsNotFound(EmailStatusEnum status)
    {
        var email = NewEmail(_me, [To(_ana)], status);
        email.SenderDeletedAt = BaseDate;
        await Save(email);

        await AssertNotFound(email.Id);
    }

    [Fact]
    public async Task GetOneEmail_DeletedBySender_RecipientStillReads()
    {
        var email = NewEmail(_ana, [To(_me)]);
        email.SenderDeletedAt = BaseDate;
        await Save(email);

        Assert.NotNull(await Get(email.Id));
    }

    [Fact]
    public async Task GetOneEmail_ToMyself_DeletedAsRecipient_StillReadsAsSender()
    {
        var email = NewEmail(_me, [To(_me, deletedAt: BaseDate)]);
        await Save(email);

        Assert.NotNull(await Get(email.Id));
        Assert.Null(await ReadAt(email.Id, _me));
    }

    [Fact]
    public async Task GetOneEmail_SenderAccountDeleted_RecipientStillReads()
    {
        var email = NewEmail(_ana, [To(_me)]);
        await Save(email);
        await using (var db = postgres.CreateContext())
        {
            await db.Users.Where(u => u.Id == _ana.Id).ExecuteDeleteAsync();
        }

        var result = await Get(email.Id);

        Assert.NotNull(result);
        Assert.Equal((_ana.Name, _ana.Email), (result.SenderName, result.SenderEmail));
    }

    // Content (ER2)

    [Fact]
    public async Task GetOneEmail_HtmlBody_IsReturnedUnchanged()
    {
        var email = NewEmail(_ana, [To(_me)]);
        email.Body = "<script>alert(1)</script>";
        await Save(email);

        Assert.Equal(email.Body, (await Get(email.Id))?.Body);
    }

    // Read mark

    [Fact]
    public async Task GetOneEmail_Recipient_MarksOnlyTheirOwnRowAsRead()
    {
        var email = NewEmail(_ana, [To(_me), To(_bob)]);
        var other = NewEmail(_ana, [To(_me)]);
        await Save(email, other);
        var before = DateTime.UtcNow.AddSeconds(-1);

        await Get(email.Id);

        var readAt = await ReadAt(email.Id, _me);
        Assert.NotNull(readAt);
        Assert.InRange(readAt.Value, before, DateTime.UtcNow.AddSeconds(1));
        Assert.Null(await ReadAt(email.Id, _bob));
        Assert.Null(await ReadAt(other.Id, _me));
    }

    [Fact]
    public async Task GetOneEmail_AlreadyRead_KeepsTheFirstReadDate()
    {
        var email = NewEmail(_ana, [To(_me, readAt: BaseDate)]);
        await Save(email);

        await Get(email.Id);

        Assert.Equal(BaseDate, await ReadAt(email.Id, _me));
    }

    [Fact]
    public async Task GetOneEmail_Sender_DoesNotMarkRecipientsAsRead()
    {
        var email = NewEmail(_me, [To(_ana)]);
        await Save(email);

        await Get(email.Id);

        Assert.Null(await ReadAt(email.Id, _ana));
    }

    private async Task<EmailDetailDataType?> Get(Guid emailId, UsersEntity? user = null)
    {
        await using var db = postgres.CreateContext();
        return await GetOneEmailClone.GetOneEmailAsync(db, (user ?? _me).Id, emailId, default);
    }

    private async Task AssertNotFound(Guid emailId)
    {
        var error = await Assert.ThrowsAsync<ValidationException>(() => Get(emailId));
        Assert.Equal(StatusCodes.Status404NotFound.ToString(), error.Message);
    }

    private async Task<DateTime?> ReadAt(Guid emailId, UsersEntity user)
    {
        await using var db = postgres.CreateContext();
        return await db.EmailRecipients
            .Where(r => r.EmailId == emailId && r.Address == user.Email)
            .Select(r => r.ReadAt)
            .SingleAsync();
    }

    private async Task Save(params EmailEntity[] emails)
    {
        await using var db = postgres.CreateContext();
        db.AddRange(emails);
        await db.SaveChangesAsync();
    }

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

    private static EmailRecipientEntity To(UsersEntity user, DateTime? readAt = null, DateTime? deletedAt = null) =>
        new() { Address = user.Email, UserId = user.Id, ReadAt = readAt, DeletedAt = deletedAt };

    private static UsersEntity NewUser(string name) =>
        new() { Email = $"{name}@devmail.test", Name = name, Password = "hash" };
}
