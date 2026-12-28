namespace DevMail.Email;

public class EmailRecipientEntity
{
    public Guid EmailId { get; init; }             // PK with Address, cascade delete
    public string Address { get; init; } = null!;  // normalized; kept even if unknown
    public Guid? UserId { get; set; }              // filled at delivery
    public DateTime? ReadAt { get; set; }
    public DateTime? DeletedAt { get; set; }       // hidden from this recipient
}