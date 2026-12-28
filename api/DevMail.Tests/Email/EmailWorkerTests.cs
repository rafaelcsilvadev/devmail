using DevMail.Data;
using DevMail.EmailJob;
using DevMail.Tests.Auth;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DevMail.Tests.Email;

public sealed class EmailWorkerTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task Job_Delivered_IsCompleted()
    {
        // The sender does not exist, so the processor handles the job without writing (CC4).
        var services = new ServiceCollection()
            .AddScoped(_ => postgres.CreateContext())
            .AddSingleton<IEmailNotifier, SilentNotifier>()
            .AddSingleton(TimeProvider.System)
            .AddScoped<EmailJobProcessor>();

        var store = await Run(NewJob(attempts: 1), services);

        Assert.Equal(["complete"], store.Actions);
    }

    [Fact]
    public async Task Job_WithAnOlderPendingOne_IsReleased()
    {
        var store = await Run(NewJob(attempts: 1), new ServiceCollection(), hasOlder: true);

        Assert.Equal(["release"], store.Actions);
    }

    // No processor registered, so every delivery throws.
    [Theory]
    [InlineData(1, "retry")]
    [InlineData(4, "retry")]
    [InlineData(5, "fail")]
    [InlineData(6, "fail")]
    public async Task Job_Failing_IsRetriedUntilTheFifthAttempt(int attempts, string expected)
    {
        var store = await Run(NewJob(attempts), new ServiceCollection());

        Assert.Equal([expected], store.Actions);
    }

    private static async Task<FakeStore> Run(EmailJobModel job, IServiceCollection services, bool hasOlder = false)
    {
        await using var provider = services.BuildServiceProvider();
        var store = new FakeStore(job, hasOlder);
        using var worker = new EmailWorker(store, provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<EmailWorker>.Instance);

        await worker.StartAsync(default);
        await store.Drained.WaitAsync(TimeSpan.FromSeconds(30));
        await worker.StopAsync(default);

        return store;
    }

    private static EmailJobModel NewJob(int attempts) => new()
    {
        Id = Guid.NewGuid(),
        EmailId = Guid.NewGuid(),
        SenderId = Guid.NewGuid(),
        IdempotencyKey = "key",
        RequestHash = "hash",
        Payload = new EmailPayload("Subject", "Body", ["ana@devmail.com"]),
        Attempts = attempts,
    };

    private sealed class SilentNotifier : IEmailNotifier
    {
        public Task PublishAsync(Guid userId, string type, Guid emailId, CancellationToken ct) => Task.CompletedTask;
    }

    // Hands out one job, then reports an empty queue.
    private sealed class FakeStore(EmailJobModel job, bool hasOlder) : IEmailJobStore
    {
        private readonly TaskCompletionSource _drained = new();
        private EmailJobModel? _next = job;

        public List<string> Actions { get; } = [];
        public Task Drained => _drained.Task;

        public Task<EmailJobModel?> ClaimAsync(CancellationToken ct)
        {
            var claimed = _next;
            _next = null;
            if (claimed is null) _drained.TrySetResult();
            return Task.FromResult(claimed);
        }

        public Task<bool> HasOlderPendingAsync(EmailJobModel job, CancellationToken ct) => Task.FromResult(hasOlder);

        public Task CompleteAsync(EmailJobModel job, CancellationToken ct) => Record("complete");

        public Task RetryAsync(EmailJobModel job, TimeSpan delay, CancellationToken ct) => Record("retry");

        public Task ReleaseAsync(EmailJobModel job, TimeSpan delay, CancellationToken ct) => Record("release");

        public Task FailAsync(EmailJobModel job, CancellationToken ct) => Record("fail");

        public Task WatchInsertsAsync(Action onInsert, CancellationToken ct) => Task.CompletedTask;

        private Task Record(string action)
        {
            Actions.Add(action);
            return Task.CompletedTask;
        }
    }
}
