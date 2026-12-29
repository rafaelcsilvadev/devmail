namespace DevMail.Share.Utils;

public static class EmailHelpers
{
    public static string EmailNormalize(this string email)
    {
        return email.Trim().ToLowerInvariant();
    }
}