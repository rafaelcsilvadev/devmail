namespace DevMail.Email.DataType;

public record EmailDetailDataType(
    Guid Id,
    string SenderName,
    string SenderEmail,
    IReadOnlyList<string> Recipients,
    string Subject,
    string Body,
    EmailStatusEnum Status,
    DateTime Date);