namespace DevMail.Auth;

public static class EmailNormalizer
{
    public const int MaxLength = 254;

    public static string Normalize(string email)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(email);

        var trimmed = email.Trim();

        if (trimmed.Length > MaxLength)
            throw new ArgumentException($"Email must be at most {MaxLength} characters.", nameof(email));

        if (!trimmed.All(char.IsAscii))
            throw new ArgumentException("Email must contain only ASCII characters.", nameof(email));

        return trimmed.ToLowerInvariant();
    }
}
