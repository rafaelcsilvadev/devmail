using System.Data.Common;
using DevMail.Email;
using DevMail.Tests.Auth;
using DevMail.Users.Entities;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace DevMail.Tests.Email;

public sealed class EmailServiceUpdateDraftTests(PostgresFixture postgres)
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

    // Content

    [Fact]
    public async Task UpdateDraft_Owner_ReplacesContentAndRecipients()
    {
        var draft = NewEmail(_me, [To(_ana)]);
        await Save(draft);

        await Update(draft.Id, [_bob.Email], "New subject", "New body");

        var saved = await Load(draft.Id);
        Assert.Equal(("New subject", "New body"), (saved.Subject, saved.Body));
        Assert.Equal([_bob.Email], Addresses(saved));
    }

    [Fact]
    public async Task UpdateDraft_Owner_KeepsEverythingElse()
    {
        var draft = NewEmail(_me, [To(_ana)]);
        await Save(draft);

        await Update(draft.Id, [_bob.Email]);

        var saved = await Load(draft.Id);
        Assert.Equal(EmailStatusEnum.Draft, saved.StatusEnum);
        Assert.Equal((draft.SenderId, draft.SenderName, draft.SenderEmail),
            (saved.SenderId, saved.SenderName, saved.SenderEmail));
        Assert.Equal((draft.CreatedAt, draft.LastJobId), (saved.CreatedAt, saved.LastJobId));
        Assert.Null(saved.SentAt);
    }

    [Fact]
    public async Task UpdateDraft_KeptAndNewRecipients_AreBothStored()
    {
        var draft = NewEmail(_me, [To(_ana), To(_me)]);
        await Save(draft);

        await Update(draft.Id, [_ana.Email, _bob.Email]);

        Assert.Equal([_ana.Email, _bob.Email], Addresses(await Load(draft.Id)));
    }

    [Fact]
    public async Task UpdateDraft_KeptRecipient_KeepsItsRow()
    {
        var draft = NewEmail(_me, [To(_ana)]);
        await Save(draft);

        await Update(draft.Id, [_ana.Email, _bob.Email]);

        var kept = (await Load(draft.Id)).Recipients.Single(r => r.Address == _ana.Email);
        Assert.Equal(_ana.Id, kept.UserId);
    }

    // Atomicity

    [Fact]
    public async Task UpdateDraft_RecipientWriteFails_ChangesNothing()
    {
        var draft = NewEmail(_me, [To(_ana)]);
        await Save(draft);
        var tooLong = new string('a', 51); // the column holds 50, so the insert fails

        await Assert.ThrowsAsync<DbUpdateException>(() => Update(draft.Id, [tooLong]));

        await AssertUnchanged(draft);
    }

    // Concurrency (ED2)

    [Fact]
    public async Task UpdateDraft_SentByWorkerDuringTheUpdate_IsConflictAndUnchanged()
    {
        var draft = NewEmail(_me, [To(_ana)]);
        await Save(draft);

        await using var db = postgres.CreateContext(new SendBeforeFirstUpdate(postgres, draft.Id));
        var error = await Assert.ThrowsAsync<ValidationException>(() => UpdateDraftClone.UpdateDraftAsync(
            db, [_bob.Email], _me.Id, draft.Id, "New subject", "New body", default));

        Assert.Equal(StatusCodes.Status409Conflict.ToString(), error.Message);
        await AssertUnchanged(draft);
    }

    // EM3

    [Fact]
    public async Task UpdateDraft_RepeatedAddresses_AreNormalizedAndStoredOnce()
    {
        var draft = NewEmail(_me, [To(_ana)]);
        await Save(draft);

        await Update(draft.Id, ["  ANA@devmail.test ", _ana.Email, "Bob@DevMail.test"]);

        Assert.Equal([_ana.Email, _bob.Email], Addresses(await Load(draft.Id)));
    }

    [Fact]
    public async Task UpdateDraft_UnknownAddress_IsKept()
    {
        var draft = NewEmail(_me, [To(_ana)]);
        await Save(draft);

        await Update(draft.Id, ["nobody@devmail.test"]);

        Assert.Equal(["nobody@devmail.test"], Addresses(await Load(draft.Id)));
    }

    [Fact]
    public async Task UpdateDraft_DoesNotTouchOtherDrafts()
    {
        var draft = NewEmail(_me, [To(_ana)]);
        var other = NewEmail(_me, [To(_ana)]);
        await Save(draft, other);

        await Update(draft.Id, [_bob.Email], "New subject", "New body");

        var saved = await Load(other.Id);
        Assert.Equal(("Subject", "Body"), (saved.Subject, saved.Body));
        Assert.Equal([_ana.Email], Addresses(saved));
    }

    // Access (ED1)

    [Fact]
    public async Task UpdateDraft_UnknownId_IsNotFound()
    {
        await AssertRefused(StatusCodes.Status404NotFound, Guid.NewGuid());
    }

    [Fact]
    public async Task UpdateDraft_AnotherUsersDraft_IsNotFoundAndUnchanged()
    {
        var draft = NewEmail(_ana, [To(_me)]);
        await Save(draft);

        await AssertRefused(StatusCodes.Status404NotFound, draft.Id);
        await AssertUnchanged(draft);
    }

    [Theory]
    [InlineData(EmailStatusEnum.Draft)]
    [InlineData(EmailStatusEnum.Sent)]
    public async Task UpdateDraft_DeletedBySender_IsNotFoundAndUnchanged(EmailStatusEnum status)
    {
        var draft = NewEmail(_me, [To(_ana)], status);
        draft.SenderDeletedAt = BaseDate;
        await Save(draft);

        await AssertRefused(StatusCodes.Status404NotFound, draft.Id);
        await AssertUnchanged(draft);
    }

    [Fact]
    public async Task UpdateDraft_RecipientOfSentEmail_IsNotFoundAndUnchanged()
    {
        var email = NewEmail(_ana, [To(_me)], EmailStatusEnum.Sent);
        await Save(email);

        await AssertRefused(StatusCodes.Status404NotFound, email.Id);
        await AssertUnchanged(email);
    }

    // ED2

    [Fact]
    public async Task UpdateDraft_AlreadySent_IsConflictAndUnchanged()
    {
        var email = NewEmail(_me, [To(_ana)], EmailStatusEnum.Sent);
        await Save(email);

        await AssertRefused(StatusCodes.Status409Conflict, email.Id);
        await AssertUnchanged(email);
    }

    // Plays the worker: marks the email as sent right before the first UPDATE on "Emails" reaches the database
    private sealed class SendBeforeFirstUpdate(PostgresFixture postgres, Guid emailId) : DbCommandInterceptor
    {
        private bool _sent;

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
        {
            await Send(command);
            return result;
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        {
            await Send(command);
            return result;
        }

        private async Task Send(DbCommand command)
        {
            if (_sent || !command.CommandText.Contains("UPDATE \"Emails\""))
            {
                return;
            }

            _sent = true;
            await using var db = postgres.CreateContext();
            await db.Emails.Where(e => e.Id == emailId)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.StatusEnum, EmailStatusEnum.Sent));
        }
    }

    private async Task Update(Guid emailId, string[] to, string subject = "New subject", string body = "New body")
    {
        await using var db = postgres.CreateContext();
        await UpdateDraftClone.UpdateDraftAsync(db, to, _me.Id, emailId, subject, body, default);
    }

    private async Task AssertRefused(int status, Guid emailId)
    {
        var error = await Assert.ThrowsAsync<ValidationException>(() => Update(emailId, [_bob.Email]));
        Assert.Equal(status.ToString(), error.Message);
    }

    private async Task AssertUnchanged(EmailEntity original)
    {
        var saved = await Load(original.Id);
        Assert.Equal((original.Subject, original.Body), (saved.Subject, saved.Body));
        Assert.Equal(Addresses(original), Addresses(saved));
    }

    private async Task<EmailEntity> Load(Guid emailId)
    {
        await using var db = postgres.CreateContext();
        return await db.Emails.Include(e => e.Recipients).SingleAsync(e => e.Id == emailId);
    }

    private async Task Save(params EmailEntity[] emails)
    {
        await using var db = postgres.CreateContext();
        db.AddRange(emails);
        await db.SaveChangesAsync();
    }

    private static string[] Addresses(EmailEntity email) =>
        email.Recipients.Select(r => r.Address).Order(StringComparer.Ordinal).ToArray();

    private static EmailEntity NewEmail(UsersEntity sender, List<EmailRecipientEntity> recipients,
        EmailStatusEnum status = EmailStatusEnum.Draft) => new()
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
