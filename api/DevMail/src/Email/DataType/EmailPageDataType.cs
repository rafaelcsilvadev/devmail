namespace DevMail.Email.DataType;

public record EmailPageDataType(IReadOnlyList<EmailSummaryDataType> Items, EmailCursorDataType? NextCursor);