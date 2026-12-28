namespace DevMail.EmailJob;



public class EmailJobModel
{
    public Guid Id { get; init; }           // becomes _id
    public Guid EmailId { get; init; }      // returned to the client
    public Guid SenderId { get; init; }
    public string IdempotencyKey { get; init; } = null!;
    public string RequestHash { get; init; } = null!;
    public EmailPayload Payload { get; init; } = null!;
    public string Status { get; init; } = "queued";
    public DateTime? LockedUntil { get; init; }
    public int Attempts { get; init; }
    public DateTime? CompletedAt { get; init; }
}