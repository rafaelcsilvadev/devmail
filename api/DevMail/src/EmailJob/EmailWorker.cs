namespace DevMail.EmailJob;

public class EmailWorker(IEmailJobStore jobs, IServiceScopeFactory scopes, ILogger<EmailWorker> logger)
    : BackgroundService
{
    private const int MaxAttempts = 5;
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(PollInterval);

        do
        {
            await DrainQueueAsync(ct);
        } while (await timer.WaitForNextTickAsync(ct));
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
            await jobs.ReleaseAsync(job, PollInterval, ct);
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
                await jobs.RetryAsync(job, PollInterval * job.Attempts, ct);
        }
    }

    private async Task FailAsync(EmailJobModel job, CancellationToken ct)
    {
        await jobs.FailAsync(job, ct);
        logger.LogError("Email job {JobId} marked as failed", job.Id);
    }
}
