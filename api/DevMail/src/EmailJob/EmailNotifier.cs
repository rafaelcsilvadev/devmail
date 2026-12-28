using System.Text.Json;
using StackExchange.Redis;

namespace DevMail.EmailJob;

public interface IEmailNotifier
{
    Task PublishAsync(Guid userId, string type, Guid emailId, CancellationToken ct);
}

public class RedisEmailNotifier(IConnectionMultiplexer redis, ILogger<RedisEmailNotifier> logger) : IEmailNotifier
{
    public static RedisChannel Channel(Guid userId) => RedisChannel.Literal($"inbox:{userId}");

    public async Task PublishAsync(Guid userId, string type, Guid emailId, CancellationToken ct)
    {
        try
        {
            var message = JsonSerializer.Serialize(new { type, emailId }, JsonSerializerOptions.Web);
            await redis.GetSubscriber().PublishAsync(Channel(userId), message);
        }
        // The email is already committed: a Redis outage must not fail or repeat the delivery.
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            logger.LogWarning("Notice for email {EmailId} not published: {Error}", emailId, ex.GetType().Name);
        }
    }
}
