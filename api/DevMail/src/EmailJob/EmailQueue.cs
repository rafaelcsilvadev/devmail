using DevMail.EmailJob.Constants;
using MongoDB.Driver;

namespace DevMail.EmailJob;

public interface IEmailQueue
{
    Task<EmailJobModel?> TryAdd(EmailJobModel job, CancellationToken ct);
}

// Worker side of the queue, kept apart so the service only sees TryAdd.
public interface IEmailJobStore
{
    Task<EmailJobModel?> ClaimAsync(CancellationToken ct);
    Task<bool> HasOlderPendingAsync(EmailJobModel job, CancellationToken ct);
    Task CompleteAsync(EmailJobModel job, CancellationToken ct);
    Task RetryAsync(EmailJobModel job, TimeSpan delay, CancellationToken ct);
    Task ReleaseAsync(EmailJobModel job, TimeSpan delay, CancellationToken ct);
    Task FailAsync(EmailJobModel job, CancellationToken ct);
    Task WatchInsertsAsync(Action onInsert, CancellationToken ct);
}

public class EmailQueue(IMongoDatabase database) : IEmailQueue, IEmailJobStore
{
    private static readonly TimeSpan LockDuration = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan Retention = TimeSpan.FromHours(24);
    private static readonly string[] Pending = [EmailJobStatus.Queued, EmailJobStatus.Processing];

    private readonly IMongoCollection<EmailJobModel> _jobs = database.GetCollection<EmailJobModel>("emailJobs");

    private static UpdateDefinitionBuilder<EmailJobModel> Update => Builders<EmailJobModel>.Update;

    public Task EnsureIndexes()
    {
        var keys = Builders<EmailJobModel>.IndexKeys;

        return _jobs.Indexes.CreateManyAsync(
        [
            new CreateIndexModel<EmailJobModel>(
                keys.Ascending(j => j.SenderId).Ascending(j => j.IdempotencyKey),
                new CreateIndexOptions { Unique = true }),
            new CreateIndexModel<EmailJobModel>(keys.Ascending(j => j.Status).Ascending(j => j.LockedUntil)),
            new CreateIndexModel<EmailJobModel>(keys.Ascending(j => j.EmailId)),
            // Removes finished jobs, which also frees their Idempotency-Key.
            new CreateIndexModel<EmailJobModel>(
                keys.Ascending(j => j.CompletedAt),
                new CreateIndexOptions { ExpireAfter = Retention }),
        ]);
    }

    public async Task<EmailJobModel?> TryAdd(EmailJobModel job, CancellationToken ct)
    {
        try
        {
            await _jobs.InsertOneAsync(job, options: null, ct);
            return null;
        }
        catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            return await _jobs.Find(j => j.SenderId == job.SenderId && j.IdempotencyKey == job.IdempotencyKey)
                .SingleAsync(ct);
        }
    }

    // Finds and locks atomically, so two workers never take the same job.
    public async Task<EmailJobModel?> ClaimAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        // Attempts count on claim, so a job that crashes the process also runs out.
        var claim = Update
            .Set(j => j.Status, EmailJobStatus.Processing)
            .Set(j => j.LockedUntil, now + LockDuration)
            .Inc(j => j.Attempts, 1);
        var oldestFirst = new FindOneAndUpdateOptions<EmailJobModel>
        {
            Sort = Builders<EmailJobModel>.Sort.Ascending(j => j.CreatedAt),
            ReturnDocument = ReturnDocument.After,
        };

        return await _jobs.FindOneAndUpdateAsync(
            j => Pending.Contains(j.Status) && (j.LockedUntil == null || j.LockedUntil < now),
            claim, oldestFirst, ct);
    }

    public Task<bool> HasOlderPendingAsync(EmailJobModel job, CancellationToken ct) =>
        _jobs.Find(j => j.EmailId == job.EmailId
                        && Pending.Contains(j.Status)
                        && j.CreatedAt < job.CreatedAt)
            .AnyAsync(ct);

    public Task CompleteAsync(EmailJobModel job, CancellationToken ct) =>
        FinishAsync(job, EmailJobStatus.Done, ct);

    public Task FailAsync(EmailJobModel job, CancellationToken ct) =>
        FinishAsync(job, EmailJobStatus.Failed, ct);

    public Task RetryAsync(EmailJobModel job, TimeSpan delay, CancellationToken ct) =>
        UpdateOwnedAsync(job, Requeue(delay), ct);

    // Gives the job back without spending the attempt.
    public Task ReleaseAsync(EmailJobModel job, TimeSpan delay, CancellationToken ct) =>
        UpdateOwnedAsync(job, Requeue(delay).Inc(j => j.Attempts, -1), ct);

    public async Task WatchInsertsAsync(Action onInsert, CancellationToken ct)
    {
        var inserts = new EmptyPipelineDefinition<ChangeStreamDocument<EmailJobModel>>()
            .Match(change => change.OperationType == ChangeStreamOperationType.Insert);

        using var cursor = await _jobs.WatchAsync(inserts, cancellationToken: ct);
        await cursor.ForEachAsync(_ => onInsert(), ct);
    }

    private static UpdateDefinition<EmailJobModel> Requeue(TimeSpan delay) => Update
        .Set(j => j.Status, EmailJobStatus.Queued)
        .Set(j => j.LockedUntil, DateTime.UtcNow + delay);

    // CompletedAt starts the TTL countdown.
    private Task FinishAsync(EmailJobModel job, string status, CancellationToken ct) =>
        UpdateOwnedAsync(job, Update
            .Set(j => j.Status, status)
            .Set(j => j.LockedUntil, null)
            .Set(j => j.CompletedAt, DateTime.UtcNow), ct);

    // Filtering on Attempts stops a late worker from overwriting a newer claim.
    private Task UpdateOwnedAsync(EmailJobModel job, UpdateDefinition<EmailJobModel> update,
        CancellationToken ct) =>
        _jobs.UpdateOneAsync(j => j.Id == job.Id && j.Attempts == job.Attempts, update, cancellationToken: ct);
}
