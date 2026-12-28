using MongoDB.Driver;

namespace DevMail.EmailJob;

public interface IEmailQueue
{
    Task<EmailJobModel?> TryAdd(EmailJobModel job, CancellationToken ct);
}

public class EmailQueue(IMongoDatabase database) : IEmailQueue
{
    private readonly IMongoCollection<EmailJobModel> _jobs = database.GetCollection<EmailJobModel>("emailJobs");

    public Task EnsureIndexes()
    {
        return _jobs.Indexes.CreateOneAsync(new CreateIndexModel<EmailJobModel>(
            Builders<EmailJobModel>.IndexKeys.Ascending(j => j.SenderId)
                .Ascending(j => j.IdempotencyKey), new CreateIndexOptions { Unique = true }));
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
}