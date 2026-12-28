namespace DevMail.EmailJob;

public record EmailPayload(string Subject, string Body, string[] Recipients);