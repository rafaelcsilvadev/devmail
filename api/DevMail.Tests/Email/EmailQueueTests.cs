using DevMail.EmailJob;
using DevMail.EmailJob.Constants;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;
using MongoDB.Driver;
using Testcontainers.MongoDb;

namespace DevMail.Tests.Email;

public sealed class MongoFixture : IAsyncLifetime
{
    // Change streams need a replica set.
    private readonly MongoDbContainer _container = new MongoDbBuilder("mongo:8.0").WithReplicaSet().Build();
    private MongoClient _client = null!;

    public async Task InitializeAsync()
    {
        BsonSerializer.TryRegisterSerializer(new GuidSerializer(GuidRepresentation.Standard));
        await _container.StartAsync();
        _client = new MongoClient(_container.GetConnectionString());
    }

    public async Task DisposeAsync() => await _container.DisposeAsync();

    public IMongoDatabase NewDatabase() => _client.GetDatabase($"test_{Guid.NewGuid():N}");
}

public sealed class EmailQueueTests(MongoFixture mongo) : IClassFixture<MongoFixture>, IAsyncLifetime
{
    private static readonly DateTime BaseDate = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Past = TimeSpan.FromSeconds(-1);

    private IMongoCollection<EmailJobModel> _jobs = null!;
    private EmailQueue _queue = null!;

    public async Task InitializeAsync()
    {
        var database = mongo.NewDatabase();
        _jobs = database.GetCollection<EmailJobModel>("emailJobs");
        _queue = new EmailQueue(database);
        await _queue.EnsureIndexes();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task EnsureIndexes_ExpiresFinishedJobsAfterOneDay()
    {
        var indexes = await (await _jobs.Indexes.ListAsync()).ToListAsync();

        var ttl = Assert.Single(indexes, i => i.Contains("expireAfterSeconds"));
        Assert.Equal(86400, ttl["expireAfterSeconds"].ToInt32());
    }

    [Fact]
    public async Task TryAdd_SameSenderAndKey_ReturnsTheStoredJob()
    {
        var first = NewJob(key: "key");
        await _queue.TryAdd(first, default);

        var existing = await _queue.TryAdd(NewJob(key: "key", senderId: first.SenderId), default);

        Assert.Equal(first.Id, existing!.Id);
    }

    [Fact]
    public async Task Claim_TakesTheOldestAndLocksIt()
    {
        var newer = NewJob(minutes: 1);
        var older = NewJob();
        await Add(newer, older);

        var claimed = await _queue.ClaimAsync(default);

        Assert.Equal((older.Id, EmailJobStatus.Processing, 1), (claimed!.Id, claimed.Status, claimed.Attempts));
        Assert.True(claimed.LockedUntil > DateTime.UtcNow);
    }

    [Fact]
    public async Task Claim_LockedJob_IsNotTakenAgain()
    {
        await Add(NewJob());
        await _queue.ClaimAsync(default);

        Assert.Null(await _queue.ClaimAsync(default));
    }

    [Fact]
    public async Task Claim_ExpiredLock_IsTakenAgain()
    {
        await Add(NewJob(status: EmailJobStatus.Processing, lockedUntil: BaseDate, attempts: 1));

        var claimed = await _queue.ClaimAsync(default);

        Assert.Equal(2, claimed!.Attempts);
    }

    [Theory]
    [InlineData(EmailJobStatus.Done)]
    [InlineData(EmailJobStatus.Failed)]
    public async Task Finished_IsNeverClaimedAndHasCompletedAt(string status)
    {
        await Add(NewJob());
        var job = (await _queue.ClaimAsync(default))!;

        await (status == EmailJobStatus.Done
            ? _queue.CompleteAsync(job, default)
            : _queue.FailAsync(job, default));

        var stored = await Load(job.Id);
        Assert.Equal(status, stored.Status);
        Assert.NotNull(stored.CompletedAt);
        Assert.Null(await _queue.ClaimAsync(default));
    }

    [Fact]
    public async Task Retry_WaitsForTheDelayAndKeepsTheAttempt()
    {
        await Add(NewJob());
        var job = (await _queue.ClaimAsync(default))!;

        await _queue.RetryAsync(job, TimeSpan.FromMinutes(1), default);

        var stored = await Load(job.Id);
        Assert.Equal((EmailJobStatus.Queued, 1), (stored.Status, stored.Attempts));
        Assert.Null(await _queue.ClaimAsync(default));
    }

    [Fact]
    public async Task Release_DoesNotSpendTheAttempt()
    {
        await Add(NewJob());
        var job = (await _queue.ClaimAsync(default))!;

        await _queue.ReleaseAsync(job, Past, default);

        Assert.Equal(1, (await _queue.ClaimAsync(default))!.Attempts);
    }

    [Fact]
    public async Task Complete_FromALateWorker_ChangesNothing()
    {
        await Add(NewJob());
        var late = (await _queue.ClaimAsync(default))!;
        await _queue.RetryAsync(late, Past, default);
        await _queue.ClaimAsync(default);

        await _queue.CompleteAsync(late, default);

        Assert.Equal(EmailJobStatus.Processing, (await Load(late.Id)).Status);
    }

    [Fact]
    public async Task HasOlderPending_OnlyForAnOlderUnfinishedJobOfTheSameEmail()
    {
        var emailId = Guid.NewGuid();
        var first = NewJob(emailId: emailId);
        var second = NewJob(emailId: emailId, minutes: 1);
        var other = NewJob(minutes: 2);
        await Add(first, second, other);

        Assert.True(await _queue.HasOlderPendingAsync(second, default));
        Assert.False(await _queue.HasOlderPendingAsync(first, default));
        Assert.False(await _queue.HasOlderPendingAsync(other, default));

        await _queue.FailAsync(first, default);

        Assert.False(await _queue.HasOlderPendingAsync(second, default));
    }

    [Fact]
    public async Task WatchInserts_SignalsANewJob()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var signal = new TaskCompletionSource();
        var watch = _queue.WatchInsertsAsync(() => signal.TrySetResult(), cancel.Token);

        // The stream only sees inserts made after it opens, so keep inserting until it reports one.
        while (!signal.Task.IsCompleted)
        {
            await _queue.TryAdd(NewJob(), cancel.Token);
            await Task.WhenAny(signal.Task, Task.Delay(200, cancel.Token));
        }

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => watch);
    }

    private async Task Add(params EmailJobModel[] jobs)
    {
        foreach (var job in jobs)
        {
            await _queue.TryAdd(job, default);
        }
    }

    private Task<EmailJobModel> Load(Guid id) => _jobs.Find(j => j.Id == id).SingleAsync();

    private static EmailJobModel NewJob(string? key = null, Guid? senderId = null, Guid? emailId = null,
        int minutes = 0, string status = EmailJobStatus.Queued, DateTime? lockedUntil = null, int attempts = 0) => new()
    {
        Id = Guid.NewGuid(),
        EmailId = emailId ?? Guid.NewGuid(),
        SenderId = senderId ?? Guid.NewGuid(),
        IdempotencyKey = key ?? Guid.NewGuid().ToString(),
        RequestHash = "hash",
        Payload = new EmailPayload("Subject", "Body", ["ana@devmail.com"]),
        CreatedAt = BaseDate.AddMinutes(minutes),
        Status = status,
        LockedUntil = lockedUntil,
        Attempts = attempts,
    };
}
