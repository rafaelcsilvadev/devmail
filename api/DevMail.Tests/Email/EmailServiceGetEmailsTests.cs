using DevMail.Email;
using DevMail.Email.Enum;
using DevMail.Email.DataType;
using DevMail.EmailJob;
using DevMail.Tests.Auth;
using DevMail.Users.Entities;
using FluentValidation;
using Microsoft.EntityFrameworkCore;

namespace DevMail.Tests.Email;

public sealed class EmailServiceGetEmailsTests(PostgresFixture postgres)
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

    // Ownership (EL1, EL2)

    [Theory]
    [InlineData(EmailBoxEnum.Inbox)]
    [InlineData(EmailBoxEnum.Sent)]
    [InlineData(EmailBoxEnum.Draft)]
    public async Task GetEmails_NoEmails_ReturnsEmptyPageWithoutCursor(EmailBoxEnum box)
    {
        var page = await Get(box);

        Assert.Empty(page.Items);
        Assert.Null(page.NextCursor);
    }

    [Theory]
    [InlineData(EmailBoxEnum.Inbox)]
    [InlineData(EmailBoxEnum.Sent)]
    [InlineData(EmailBoxEnum.Draft)]
    public async Task GetEmails_EmailsBetweenOtherUsers_ReturnsNothing(EmailBoxEnum box)
    {
        await Save(Sent(_ana, [To(_bob)]), Draft(_ana, [To(_bob)]));

        Assert.Empty((await Get(box)).Items);
    }

    [Fact]
    public async Task GetEmails_Inbox_ReturnsOnlyReceivedMail()
    {
        var received = Sent(_ana, [To(_me)]);
        await Save(received, Sent(_me, [To(_ana)]), Draft(_me, [To(_ana)]));

        Assert.Equal([received.Id], await Ids(EmailBoxEnum.Inbox));
    }

    [Fact]
    public async Task GetEmails_Inbox_HidesAnotherSendersDraft() // EL2
    {
        await Save(Draft(_ana, [To(_me)]));

        Assert.Empty((await Get(EmailBoxEnum.Inbox)).Items);
    }

    [Fact]
    public async Task GetEmails_Inbox_AddressWithoutDeliveredUser_IsNotListed()
    {
        await Save(Sent(_ana, [new EmailRecipientEntity { Address = _me.Email, UserId = null }]));

        Assert.Empty((await Get(EmailBoxEnum.Inbox)).Items);
    }

    [Fact]
    public async Task GetEmails_Sent_ReturnsOnlyMySentMail()
    {
        var sent = Sent(_me, [To(_ana)]);
        await Save(sent, Draft(_me, [To(_ana)]), Sent(_ana, [To(_me)]));

        Assert.Equal([sent.Id], await Ids(EmailBoxEnum.Sent));
    }

    [Fact]
    public async Task GetEmails_Draft_ReturnsOnlyMyDrafts()
    {
        var draft = Draft(_me, [To(_ana)]);
        await Save(draft, Sent(_me, [To(_ana)]), Draft(_ana, [To(_me)]));

        Assert.Equal([draft.Id], await Ids(EmailBoxEnum.Draft));
    }

    [Fact]
    public async Task GetEmails_SentToMyself_AppearsInInboxAndSent()
    {
        var email = Sent(_me, [To(_me)]);
        await Save(email);

        Assert.Equal([email.Id], await Ids(EmailBoxEnum.Inbox));
        Assert.Equal([email.Id], await Ids(EmailBoxEnum.Sent));
    }

    [Fact]
    public async Task GetEmails_SeveralRecipients_ListsTheEmailOnce()
    {
        var email = Sent(_ana, [To(_me), To(_bob), To(_ana)]);
        await Save(email);

        Assert.Equal([email.Id], await Ids(EmailBoxEnum.Inbox));
    }

    // Deletion (E8, E9, CC5)

    [Fact]
    public async Task GetEmails_DeletedByMeAsRecipient_HidesItFromMyInboxOnly() // EX1
    {
        var email = Sent(_ana, [To(_me, deletedAt: BaseDate), To(_bob)]);
        await Save(email);

        Assert.Empty((await Get(EmailBoxEnum.Inbox)).Items);
        Assert.Equal([email.Id], await Ids(EmailBoxEnum.Inbox, _bob));
        Assert.Equal([email.Id], await Ids(EmailBoxEnum.Sent, _ana));
    }

    [Fact]
    public async Task GetEmails_DeletedByAnotherRecipient_StaysInMyInbox()
    {
        var email = Sent(_ana, [To(_me), To(_bob, deletedAt: BaseDate)]);
        await Save(email);

        Assert.Equal([email.Id], await Ids(EmailBoxEnum.Inbox));
    }

    [Theory]
    [InlineData(EmailBoxEnum.Sent)]
    [InlineData(EmailBoxEnum.Draft)]
    public async Task GetEmails_DeletedByMeAsSender_IsHidden(EmailBoxEnum box)
    {
        var email = box == EmailBoxEnum.Sent ? Sent(_me, [To(_ana)]) : Draft(_me, [To(_ana)]);
        email.SenderDeletedAt = BaseDate;
        await Save(email);

        Assert.Empty((await Get(box)).Items);
    }

    [Fact]
    public async Task GetEmails_DeletedBySender_StaysInRecipientInbox()
    {
        var email = Sent(_ana, [To(_me)]);
        email.SenderDeletedAt = BaseDate;
        await Save(email);

        Assert.Equal([email.Id], await Ids(EmailBoxEnum.Inbox));
    }

    [Fact]
    public async Task GetEmails_SenderAccountDeleted_KeepsEmailWithSenderCopy() // E9, CC5
    {
        await Save(Sent(_ana, [To(_me)]));
        await using (var db = postgres.CreateContext())
        {
            await db.Users.Where(u => u.Id == _ana.Id).ExecuteDeleteAsync();
        }

        var item = Assert.Single((await Get(EmailBoxEnum.Inbox)).Items);
        Assert.Equal((_ana.Name, _ana.Email), (item.SenderName, item.SenderEmail));
    }

    // Summary content

    [Fact]
    public async Task GetEmails_Sent_MapsTheSummary()
    {
        var email = Sent(_me, [To(_ana), new EmailRecipientEntity { Address = "ghost@devmail.test" }], minute: 5);
        await Save(email);

        var item = Assert.Single((await Get(EmailBoxEnum.Sent)).Items);

        Assert.Equal(email.Id, item.Id);
        Assert.Equal((_me.Name, _me.Email), (item.SenderName, item.SenderEmail));
        Assert.Equal(email.Subject, item.Subject);
        Assert.Equal(email.SentAt, item.Date);
        Assert.Equal([_ana.Email, "ghost@devmail.test"], item.Recipients.Order());
    }

    [Fact]
    public async Task GetEmails_Draft_UsesCreationDate()
    {
        var draft = Draft(_me, [To(_ana)], minute: 7);
        await Save(draft);

        Assert.Equal(draft.CreatedAt, Assert.Single((await Get(EmailBoxEnum.Draft)).Items).Date);
    }

    [Fact]
    public async Task GetEmails_Inbox_IsReadReflectsOnlyMyOwnRead()
    {
        var readByMe = Sent(_ana, [To(_me, readAt: BaseDate), To(_bob)], minute: 2);
        var readByOther = Sent(_ana, [To(_me), To(_bob, readAt: BaseDate)], minute: 1);
        await Save(readByMe, readByOther);

        var items = (await Get(EmailBoxEnum.Inbox)).Items;

        Assert.Equal([(readByMe.Id, true), (readByOther.Id, false)], items.Select(i => (i.Id, i.IsRead)));
    }

    [Theory]
    [InlineData(EmailBoxEnum.Sent)]
    [InlineData(EmailBoxEnum.Draft)]
    public async Task GetEmails_OutsideInbox_IsAlwaysRead(EmailBoxEnum box)
    {
        await Save(box == EmailBoxEnum.Sent ? Sent(_me, [To(_ana)]) : Draft(_me, [To(_ana)]));

        Assert.True(Assert.Single((await Get(box)).Items).IsRead);
    }

    // Ordering and keyset pagination

    [Theory]
    [InlineData(EmailBoxEnum.Inbox)]
    [InlineData(EmailBoxEnum.Sent)]
    [InlineData(EmailBoxEnum.Draft)]
    public async Task GetEmails_AnyBox_OrdersNewestFirst(EmailBoxEnum box)
    {
        var emails = new[] { 2, 3, 1 }.Select(minute => InBox(box, minute)).ToArray();
        await Save(emails);

        Assert.Equal([emails[1].Id, emails[0].Id, emails[2].Id], await Ids(box));
    }

    [Theory]
    [InlineData(EmailBoxEnum.Inbox)]
    [InlineData(EmailBoxEnum.Sent)]
    [InlineData(EmailBoxEnum.Draft)]
    public async Task GetEmails_Paging_VisitsEveryEmailOnceInOrder(EmailBoxEnum box)
    {
        var emails = Enumerable.Range(1, 5).Select(minute => InBox(box, minute)).ToArray();
        await Save(emails);

        var ids = await IdsByPage(box, limit: 2);

        Assert.Equal(emails.Reverse().Select(e => e.Id), ids);
    }

    [Theory]
    [InlineData(EmailBoxEnum.Inbox)]
    [InlineData(EmailBoxEnum.Sent)]
    [InlineData(EmailBoxEnum.Draft)]
    public async Task GetEmails_Paging_SameDate_NeitherRepeatsNorSkips(EmailBoxEnum box)
    {
        var emails = Enumerable.Range(0, 5).Select(_ => InBox(box, minute: 1)).ToArray();
        await Save(emails);

        var ids = await IdsByPage(box, limit: 2);

        Assert.Equal(await Ids(box), ids);
        Assert.Equal(emails.Select(e => e.Id).Order(), ids.Order());
    }

    [Fact]
    public async Task GetEmails_NewEmailBetweenPages_DoesNotShiftTheNextPage()
    {
        var emails = Enumerable.Range(1, 4).Select(minute => InBox(EmailBoxEnum.Inbox, minute)).ToArray();
        await Save(emails);
        var first = await Get(EmailBoxEnum.Inbox, limit: 2);
        await Save(InBox(EmailBoxEnum.Inbox, minute: 10));

        var second = await Get(EmailBoxEnum.Inbox, first.NextCursor, limit: 2);

        Assert.Equal([emails[1].Id, emails[0].Id], second.Items.Select(i => i.Id));
    }

    [Theory]
    [InlineData(3, false)]
    [InlineData(2, true)]
    public async Task GetEmails_CursorOnlyWhenThereIsMore(int limit, bool hasMore)
    {
        await Save(Enumerable.Range(1, 3).Select(minute => InBox(EmailBoxEnum.Inbox, minute)).ToArray());

        var page = await Get(EmailBoxEnum.Inbox, limit: limit);

        Assert.Equal(limit, page.Items.Count);
        Assert.Equal(hasMore, page.NextCursor is not null);
    }

    // Page size and cursor abuse (EL3)

    [Theory]
    [InlineData(null, 10)]
    [InlineData(1, 1)]
    [InlineData(50, 50)]
    public async Task GetEmails_Limit_DefaultsToTenAndAcceptsTheRange(int? limit, int expected)
    {
        await Save(Enumerable.Range(1, 55).Select(minute => InBox(EmailBoxEnum.Inbox, minute)).ToArray());

        Assert.Equal(expected, (await Get(EmailBoxEnum.Inbox, limit: limit)).Items.Count);
    }

    [Theory]
    [InlineData(51)]
    [InlineData(int.MaxValue)]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(int.MinValue)]
    public async Task GetEmails_LimitOutOfRange_Throws(int limit) // EL3
    {
        await Assert.ThrowsAsync<ValidationException>(() => Get(EmailBoxEnum.Inbox, limit: limit));
    }

    [Theory]
    [InlineData(EmailBoxEnum.Inbox)]
    [InlineData(EmailBoxEnum.Sent)]
    [InlineData(EmailBoxEnum.Draft)]
    public async Task GetEmails_ForgedCursor_NeverExposesOtherUsersMail(EmailBoxEnum box)
    {
        await Save(Sent(_ana, [To(_bob)]), Draft(_ana, [To(_bob)]));
        var forged = new EmailCursorDataType(DateTime.SpecifyKind(DateTime.MaxValue.Date, DateTimeKind.Utc), Guid.Empty);

        Assert.Empty((await Get(box, forged)).Items);
    }

    [Fact]
    public async Task GetEmails_CursorOlderThanEverything_ReturnsEmptyPage()
    {
        await Save(InBox(EmailBoxEnum.Inbox, minute: 1));

        var page = await Get(EmailBoxEnum.Inbox, new EmailCursorDataType(BaseDate, Guid.Empty));

        Assert.Empty(page.Items);
        Assert.Null(page.NextCursor);
    }

    [Fact]
    public async Task GetEmails_UndefinedBox_Throws()
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Get((EmailBoxEnum)99));
    }

    private async Task<EmailPageDataType> Get(EmailBoxEnum box, EmailCursorDataType? cursor = null, int? limit = null,
        UsersEntity? user = null)
    {
        await using var db = postgres.CreateContext();
        var service = new EmailService(new UnusedQueue(), db, null!, TimeProvider.System);
        return await service.GetEmailsAsync((user ?? _me).Id, box, cursor, limit, default);
    }

    private async Task<List<Guid>> Ids(EmailBoxEnum box, UsersEntity? user = null) =>
        (await Get(box, user: user)).Items.Select(i => i.Id).ToList();

    private async Task<List<Guid>> IdsByPage(EmailBoxEnum box, int limit)
    {
        var ids = new List<Guid>();
        EmailCursorDataType? cursor = null;

        // Bounded so a cursor that never advances fails instead of hanging.
        for (var page = 0; page < 10; page++)
        {
            var result = await Get(box, cursor, limit);
            ids.AddRange(result.Items.Select(i => i.Id));
            cursor = result.NextCursor;

            if (cursor is null)
            {
                return ids;
            }
        }

        throw new InvalidOperationException("Pagination did not end.");
    }

    private async Task Save(params EmailEntity[] emails)
    {
        await using var db = postgres.CreateContext();
        db.AddRange(emails);
        await db.SaveChangesAsync();
    }

    private EmailEntity InBox(EmailBoxEnum box, int minute) => box switch
    {
        EmailBoxEnum.Inbox => Sent(_ana, [To(_me)], minute),
        EmailBoxEnum.Sent => Sent(_me, [To(_ana)], minute),
        _ => Draft(_me, [To(_ana)], minute)
    };

    private static EmailEntity Sent(UsersEntity sender, List<EmailRecipientEntity> recipients, int minute = 1) =>
        NewEmail(sender, recipients, EmailStatusEnum.Sent, createdAt: BaseDate, sentAt: BaseDate.AddMinutes(minute));

    private static EmailEntity Draft(UsersEntity sender, List<EmailRecipientEntity> recipients, int minute = 1) =>
        NewEmail(sender, recipients, EmailStatusEnum.Draft, createdAt: BaseDate.AddMinutes(minute), sentAt: null);

    private static EmailEntity NewEmail(UsersEntity sender, List<EmailRecipientEntity> recipients,
        EmailStatusEnum status, DateTime createdAt, DateTime? sentAt) => new()
    {
        Id = Guid.NewGuid(),
        SenderId = sender.Id,
        SenderEmail = sender.Email,
        SenderName = sender.Name,
        Subject = "Subject",
        Body = "Body",
        StatusEnum = status,
        LastJobId = Guid.NewGuid(),
        CreatedAt = createdAt,
        SentAt = sentAt,
        Recipients = recipients
    };

    private static EmailRecipientEntity To(UsersEntity user, DateTime? readAt = null, DateTime? deletedAt = null) =>
        new() { Address = user.Email, UserId = user.Id, ReadAt = readAt, DeletedAt = deletedAt };

    private static UsersEntity NewUser(string name) =>
        new() { Email = $"{name}@devmail.test", Name = name, Password = "hash" };

    private sealed class UnusedQueue : IEmailQueue
    {
        public Task<EmailJobModel?> TryAdd(EmailJobModel job, CancellationToken ct) =>
            throw new NotSupportedException("Listing must not touch the queue.");
    }
}
