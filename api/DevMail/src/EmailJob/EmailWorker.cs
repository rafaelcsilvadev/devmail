using System.Threading.Channels;

namespace DevMail.EmailJob;

public class EmailWorker(IEmailJobStore jobs, IServiceScopeFactory scopes, ILogger<EmailWorker> logger)
    : BackgroundService
{
    private const int MaxAttempts = 5;
    private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    // One pending signal is enough: a drain takes every job in the queue.
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    protected override Task ExecuteAsync(CancellationToken ct) =>
        Task.WhenAll(WatchAsync(ct), ProcessAsync(ct));

    private async Task ProcessAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await DrainQueueAsync(ct);
            await WaitForWorkAsync(ct);
        }
    }

    private async Task WaitForWorkAsync(CancellationToken ct)
    {
        using var sweep = CancellationTokenSource.CreateLinkedTokenSource(ct);
        sweep.CancelAfter(SweepInterval);

        try
        {
            await _wake.Reader.ReadAsync(sweep.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Sweep: expired locks, retries and inserts the stream missed.
        }
    }

    private async Task WatchAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await jobs.WatchInsertsAsync(() => _wake.Writer.TryWrite(true), ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError("Email change stream unavailable: {Error}", ex.GetType().Name);
            }

            await Task.Delay(RetryDelay, ct);
            // Picks up what was inserted while the stream was down.
            _wake.Writer.TryWrite(true);
        }
    }

    private async Task DrainQueueAsync(CancellationToken ct)
    {
        try
        {
            while (await jobs.ClaimAsync(ct) is { } job)
            {
                await HandleAsync(job, ct);
            }
        }
        // An unhandled exception here would stop the whole host.
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError("Email queue unavailable: {Error}", ex.GetType().Name);
        }
    }

    private async Task HandleAsync(EmailJobModel job, CancellationToken ct)
    {
        if (job.Attempts > MaxAttempts)
        {
            // Only reachable when the process died on every attempt.
            await FailAsync(job, ct);
        }
        else if (await jobs.HasOlderPendingAsync(job, ct))
        {
            // An earlier version of this email goes first.
            await jobs.ReleaseAsync(job, RetryDelay, ct);
        }
        else
        {
            await DeliverAsync(job, ct);
        }
    }

    private async Task DeliverAsync(EmailJobModel job, CancellationToken ct)
    {
        try
        {
            // AppDbContext is scoped: one scope per job.
            await using var scope = scopes.CreateAsyncScope();
            var processor = scope.ServiceProvider.GetRequiredService<EmailJobProcessor>();

            await processor.ProcessAsync(job, ct);
            await jobs.CompleteAsync(job, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Id and error type only: no subject, body or addresses in the logs.
            logger.LogError("Email job {JobId} failed on attempt {Attempt}: {Error}",
                job.Id, job.Attempts, ex.GetType().Name);

            if (job.Attempts >= MaxAttempts)
                await FailAsync(job, ct);
            else
                await jobs.RetryAsync(job, RetryDelay * job.Attempts, ct);
        }
    }

    private async Task FailAsync(EmailJobModel job, CancellationToken ct)
    {
        await jobs.FailAsync(job, ct);
        logger.LogError("Email job {JobId} marked as failed", job.Id);
    }
}
