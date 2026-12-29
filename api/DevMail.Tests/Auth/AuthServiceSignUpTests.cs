using DevMail.Auth;
using DevMail.Users.Entities;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace DevMail.Tests.Auth;

// Expectations come from api/.plans/auth.md, not from the current implementation.
public sealed class AuthServiceSignUpTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const string Email = "user@devmail.test";
    private const string Password = "correct-password ";

    public async Task InitializeAsync()
    {
        await using var db = postgres.CreateContext();
        await db.Users.ExecuteDeleteAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task SignUp_NewEmail_StoresHashedPassword() // X4
    {
        var created = await SignUp(Email);

        var user = await SingleUser();
        Assert.Equal(user.Id, created?.Id);
        Assert.Equal(Email, user.Email);
        Assert.Equal("Ann", user.Name);
        Assert.NotEqual(Password, user.Password);
        Assert.Equal(PasswordVerificationResult.Success,
            new PasswordHasher<UsersEntity>().VerifyHashedPassword(user, user.Password, Password));
    }

    [Fact]
    public async Task SignUp_MixedCaseEmailWithSpaces_StoresNormalizedEmail() // SU4
    {
        await SignUp("  User@DevMail.TEST ");

        Assert.Equal(Email, (await SingleUser()).Email);
    }

    [Theory]
    [InlineData(Email)] // SU1
    [InlineData(" USER@devmail.test ")] // SU4
    public async Task SignUp_RegisteredEmail_Throws(string email)
    {
        await SignUp(Email);

        await Assert.ThrowsAsync<ValidationException>(() => SignUp(email));

        await SingleUser();
    }

    [Fact]
    public async Task SignUp_LosesRaceForSameEmail_ThrowsConflict() // SU3
    {
        await using var db = postgres.CreateContext(new RivalInsert(postgres, Email));

        var error = await Assert.ThrowsAsync<ValidationException>(
            () => new AuthService(db).SignUpAsync(Email, Password, "Ann", default));

        Assert.Equal(StatusCodes.Status409Conflict.ToString(), error.Message);
        await SingleUser();
    }

    private async Task<UsersEntity?> SignUp(string email)
    {
        await using var db = postgres.CreateContext();
        return await new AuthService(db).SignUpAsync(email, Password, "Ann", default);
    }

    private async Task<UsersEntity> SingleUser()
    {
        await using var db = postgres.CreateContext();
        return Assert.Single(await db.Users.ToListAsync());
    }

    // Inserts the same email right before the service saves, making the race deterministic.
    internal sealed class RivalInsert(PostgresFixture postgres, string email) : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            await using var db = postgres.CreateContext();
            db.Add(new UsersEntity { Email = email, Name = "Rival", Password = "rival-hash" });
            await db.SaveChangesAsync(cancellationToken);
            return result;
        }
    }
}
