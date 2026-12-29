namespace DevMail.Email.DataType;

public record EmailSummaryDataType(
    Guid Id,
    string SenderName,
    string SenderEmail,
    IReadOnlyList<string> Recipients,
    string Subject,
    DateTime Date,
    bool IsRead);