using System.Text;
using Microsoft.IdentityModel.Tokens;

namespace DevMail.Auth.JWT;

public sealed class JwtOptions
{
    public const string Section = "Jwt";

    // HS256 needs a key of at least 256 bits
    private const int MinKeyBytes = 32;

    public string Issuer { get; init; } = "";
    public string Audience { get; init; } = "";
    public string Key { get; init; } = "";

    public static JwtOptions From(IConfiguration configuration)
    {
        var options = configuration.GetSection(Section).Get<JwtOptions>();

        if (options is null
            || string.IsNullOrWhiteSpace(options.Issuer)
            || string.IsNullOrWhiteSpace(options.Audience)
            || Encoding.UTF8.GetByteCount(options.Key) < MinKeyBytes)
        {
            throw new InvalidOperationException(
                "Jwt:Issuer, Jwt:Audience and Jwt:Key (32 bytes or more) must be configured.");
        }

        return options;
    }

    public SymmetricSecurityKey SigningKey() => new(Encoding.UTF8.GetBytes(Key));

    public TokenValidationParameters ValidationParameters() => new()
    {
        ValidIssuer = Issuer,
        ValidAudience = Audience,
        IssuerSigningKey = SigningKey(),
        ValidateIssuerSigningKey = true,
        ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
        ClockSkew = TimeSpan.FromSeconds(30),
    };
}
