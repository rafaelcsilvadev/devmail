using DevMail.Users.Entities;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace DevMail.Auth.JWT;

public interface ITokenService
{
    string Create(UsersEntity user);
}

public class TokenService(JwtOptions options, TimeProvider time) : ITokenService
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromDays(30);

    public string Create(UsersEntity user)
    {
        var now = time.GetUtcNow().UtcDateTime;

        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = options.Issuer,
            Audience = options.Audience,
            IssuedAt = now,
            NotBefore = now,
            Expires = now.Add(Lifetime),
            Claims = new Dictionary<string, object>
            {
                [JwtRegisteredClaimNames.Sub] = user.Id.ToString(),
                [JwtRegisteredClaimNames.Email] = user.Email,
            },
            SigningCredentials = new SigningCredentials(options.SigningKey(), SecurityAlgorithms.HmacSha256),
        });
    }
}
