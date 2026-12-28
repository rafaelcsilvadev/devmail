namespace DevMail.Email.Enum;

public enum EmailSendStatusEnum
{
    Queued,         // new job stored -> 202
    AlreadyQueued,  // same key, same request -> 202 (EM6)
    KeyConflict,    // same key, another request -> 422 (EM7)
}