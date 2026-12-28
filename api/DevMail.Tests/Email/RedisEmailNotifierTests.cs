using System.Reflection;
using DevMail.EmailJob;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;

namespace DevMail.Tests.Email;

public sealed class RedisEmailNotifierTests
{
    [Fact]
    public async Task Publish_SendsTypeAndEmailIdToTheUserChannel()
    {
        var userId = Guid.NewGuid();
        var emailId = Guid.NewGuid();
        var published = new List<(string Channel, string Message)>();
        var notifier = NewNotifier((channel, message) =>
        {
            published.Add((channel, message));
            return Task.FromResult(1L);
        });

        await notifier.PublishAsync(userId, "newEmail", emailId, default);

        Assert.Equal([($"inbox:{userId}", $$"""{"type":"newEmail","emailId":"{{emailId}}"}""")], published);
    }

    [Theory]
    [MemberData(nameof(RedisFailures))]
    public async Task Publish_RedisFailure_DoesNotThrow(Exception failure)
    {
        var notifier = NewNotifier((_, _) => Task.FromException<long>(failure));

        await notifier.PublishAsync(Guid.NewGuid(), "newEmail", Guid.NewGuid(), default);
    }

    public static TheoryData<Exception> RedisFailures => new()
    {
        new RedisConnectionException(ConnectionFailureType.UnableToConnect, "down"),
        new TimeoutException(),
    };

    private static RedisEmailNotifier NewNotifier(Func<string, string, Task<long>> publish)
    {
        var subscriber = Fake<ISubscriber>.Create((_, args) => publish(args[0]!.ToString()!, args[1]!.ToString()!));
        var redis = Fake<IConnectionMultiplexer>.Create((_, _) => subscriber);
        return new RedisEmailNotifier(redis, NullLogger<RedisEmailNotifier>.Instance);
    }

    // Stands in for the large Redis interfaces without a mocking package.
    public class Fake<T> : DispatchProxy where T : class
    {
        private Func<MethodInfo, object?[], object?> _handler = null!;

        public static T Create(Func<MethodInfo, object?[], object?> handler)
        {
            var proxy = Create<T, Fake<T>>();
            ((Fake<T>)(object)proxy)._handler = handler;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args) => _handler(method!, args ?? []);
    }
}
