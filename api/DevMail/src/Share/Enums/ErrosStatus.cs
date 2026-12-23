namespace DevMail.Share.Enums;

public enum ErrosStatus
{
  Unauthorized,
  Conflict,
  ServerError,
}

public static class ErrosStatusMessage
{
    public static string ToMessage(this ErrosStatus error) => error switch
    {
      ErrosStatus.Conflict => "409 Conflict",
      ErrosStatus.Unauthorized => "401 Unauthorized",
      ErrosStatus.ServerError => "500 Internal Server Error",
      _ => throw new ArgumentOutOfRangeException(nameof(error))
    };

    public static int ToStatusCode(this ErrosStatus error) => error switch
    {
        ErrosStatus.Conflict => 409,
        ErrosStatus.Unauthorized => 401,
        ErrosStatus.ServerError => 500,
        _ => throw new ArgumentOutOfRangeException(nameof(error))
    };
}

