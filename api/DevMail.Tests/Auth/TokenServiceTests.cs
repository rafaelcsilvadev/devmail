using DevMail.Auth;
using DevMail.Auth.JWT;
using DevMail.Users.Entities;
using Microsoft.IdentityModel.JsonWebTokens;

namespace DevMail.Tests.Auth;

// Expectations come from api/.plans/auth.md, not from the current implementation.
public sealed class TokenServiceTests
{
    private static readonly JwtOptions Options = OptionsWithKey('a');
    private static readonly UsersEntity User = new() { Id = Guid.NewGuid(), Email = "user@devmail.test" };

    [Fact]
    public async Task Create_ValidToken_CarriesUserIdAndEmail()
    {
        var result = await Validate(Token(TimeProvider.System), Options);

        Assert.True(result.IsValid);
        Assert.Equal(User.Id.ToString(), result.Claims[JwtRegisteredClaimNames.Sub]);
        Assert.Equal(User.Email, result.Claims[JwtRegisteredClaimNames.Email]);
    }

    [Fact]
    public void Create_Token_ExpiresInThirtyDays() // A2
    {
        var token = new JsonWebToken(Token(TimeProvider.System));

        Assert.Equal(TimeSpan.FromDays(30), token.ValidTo - token.IssuedAt);
    }

    [Fact]
    public async Task Validate_ExpiredToken_IsRejected()
    {
        var past = new FixedTime(DateTimeOffset.UtcNow.AddDays(-31));

        Assert.False((await Validate(Token(past), Options)).IsValid);
    }

    [Fact]
    public async Task Validate_TokenSignedWithAnotherKey_IsRejected()
    {
        Assert.False((await Validate(Token(TimeProvider.System), OptionsWithKey('b'))).IsValid);
    }

    private static JwtOptions OptionsWithKey(char filler) =>
        new() { Issuer = "devmail", Audience = "devmail", Key = new string(filler, 32) };

    private static string Token(TimeProvider time) => new TokenService(Options, time).Create(User);

    private static Task<Microsoft.IdentityModel.Tokens.TokenValidationResult> Validate(string token, JwtOptions options) =>
        new JsonWebTokenHandler().ValidateTokenAsync(token, options.ValidationParameters());

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
