using System.Net.ServerSentEvents;
using DevMail.Email;
using DevMail.Email.DataType;
using DevMail.EmailJob;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;

namespace DevMail.Tests.Email;

// A real Redis: ChannelMessageQueue cannot be faked.
public sealed class RedisFixture : IAsyncLifetime
{
    private readonly IContainer _container = new ContainerBuilder("redis:7-alpine")
        .WithPortBinding(6379, assignRandomHostPort: true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Ready to accept connections"))
        .Build();

    public IConnectionMultiplexer Redis { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        Redis = await ConnectionMultiplexer.ConnectAsync($"{_container.Hostname}:{_container.GetMappedPublicPort(6379)}");
    }

    public async Task DisposeAsync()
    {
        await Redis.DisposeAsync();
        await _container.DisposeAsync();
    }
}

public sealed class EmailServiceStreamTests(RedisFixture fixture) : IClassFixture<RedisFixture>
{
    private readonly Guid _userId = Guid.NewGuid();
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(30));

    [Fact]
    public async Task Stream_StartsWithPing()
    {
        await using var stream = Open();

        var item = await Next(stream);

        Assert.Equal("ping", item.EventType);
        Assert.Null(item.Data);
    }

    [Theory]
    [InlineData("newEmail")]
    [InlineData("draftReturned")]
    public async Task Stream_Notice_IsSentAsAnEventNamedAfterItsType(string type)
    {
        var emailId = Guid.NewGuid();
        await using var stream = Open();
        await Next(stream);

        await Publish(_userId, type, emailId);
        var item = await Next(stream);

        Assert.Equal(type, item.EventType);
        Assert.Equal(new EmailNoticeDataType(type, emailId), item.Data);
    }

    [Fact]
    public async Task Stream_DoesNotReceiveAnotherUsersNotice()
    {
        var mine = Guid.NewGuid();
        await using var stream = Open();
        await Next(stream);

        await Publish(Guid.NewGuid(), "newEmail", Guid.NewGuid());
        await Publish(_userId, "newEmail", mine);
        var item = await Next(stream);

        Assert.Equal(mine, item.Data!.EmailId); // ST1
    }

    [Fact]
    public async Task Stream_WithoutNotices_SendsPingAsKeepAlive()
    {
        await using var stream = Open();
        await Next(stream);

        var item = await Next(stream);

        Assert.Equal("ping", item.EventType);
    }

    [Fact]
    public async Task Stream_ExpiredToken_IsEmptyAndDoesNotSubscribe()
    {
        await using var stream = Open(expiresIn: TimeSpan.FromSeconds(-1));

        Assert.False(await stream.MoveNextAsync());
        Assert.Equal(0, await Subscribers());
    }

    [Fact]
    public async Task Stream_TokenExpires_ClosesAndUnsubscribes()
    {
        await using var stream = Open(expiresIn: TimeSpan.FromSeconds(1));
        await Next(stream);

        Assert.False(await stream.MoveNextAsync()); // ST3
        Assert.Equal(0, await Subscribers());
    }

    [Fact]
    public async Task Stream_ClientDisconnects_ClosesAndUnsubscribes()
    {
        using var client = new CancellationTokenSource();
        await using var stream = Open(ct: client.Token);
        await Next(stream);
        Assert.Equal(1, await Subscribers());
        await Next(stream); // The probe published by the line above.

        client.CancelAfter(TimeSpan.FromMilliseconds(100));

        Assert.False(await stream.MoveNextAsync());
        Assert.Equal(0, await Subscribers());
    }

    private IAsyncEnumerator<SseItem<EmailNoticeDataType?>> Open(TimeSpan? expiresIn = null,
        CancellationToken? ct = null)
    {
        // The stream uses neither the queue nor the database.
        var service = new EmailService(null!, null!, fixture.Redis, TimeProvider.System);
        var token = ct ?? _timeout.Token;
        return service
            .EmailStreamAsync(_userId, DateTimeOffset.UtcNow + (expiresIn ?? TimeSpan.FromMinutes(5)), token)
            .GetAsyncEnumerator(token);
    }

    private static async Task<SseItem<EmailNoticeDataType?>> Next(
        IAsyncEnumerator<SseItem<EmailNoticeDataType?>> stream)
    {
        Assert.True(await stream.MoveNextAsync());
        return stream.Current;
    }

    private Task Publish(Guid userId, string type, Guid emailId) =>
        new RedisEmailNotifier(fixture.Redis, NullLogger<RedisEmailNotifier>.Instance)
            .PublishAsync(userId, type, emailId, default);

    // PUBLISH answers with the number of subscribers that received the message.
    private Task<long> Subscribers() =>
        fixture.Redis.GetSubscriber().PublishAsync(RedisEmailNotifier.Channel(_userId),
            """{"type":"probe","emailId":"00000000-0000-0000-0000-000000000000"}""");
}
