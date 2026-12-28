using DevMail.Email.Enum;

namespace DevMail.Email.DataType;

public record EmailSendDataType(Guid? Id, EmailSendStatusEnum Status); // Id is null on KeyConflict