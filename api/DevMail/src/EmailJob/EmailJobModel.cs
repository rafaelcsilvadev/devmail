using DevMail.EmailJob.Constants;

namespace DevMail.EmailJob;



public class EmailJobModel
{
    public Guid Id { get; init; }           // becomes _id
    public Guid EmailId { get; init; }      // returned to the client
    public Guid SenderId { get; init; }
    public string IdempotencyKey { get; init; } = null!;
    public string RequestHash { get; init; } = null!;
    public EmailPayload Payload { get; init; } = null!;
    public bool IsDraft { get; init; }      // the row must already exist; if it is gone, do not deliver
    public string Status { get; init; } = EmailJobStatus.Queued;
    public DateTime? LockedUntil { get; init; }  // claimed, or waiting for a retry, until this time
    public int Attempts { get; init; }           // times a worker claimed the job
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow; // the oldest job goes first
    public DateTime? CompletedAt { get; init; }  // set on done and failed; the TTL index reads it
}
