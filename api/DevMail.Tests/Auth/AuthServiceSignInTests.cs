using DevMail.Auth;
using DevMail.Users.Entities;
using FluentValidation;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace DevMail.Tests.Auth;

// Expectations come from api/.plans/auth.md, not from the current implementation.
public sealed class AuthServiceSignInTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const string Email = "user@devmail.test";
    private const string Password = "correct-password";

    public async Task InitializeAsync()
    {
        await using var db = postgres.CreateContext();
        await db.Users.ExecuteDeleteAsync();

        var user = new UsersEntity { Email = Email, Name = "Seed", Password = "" };
        user.Password = new PasswordHasher<UsersEntity>().HashPassword(user, Password);
        db.Add(user);
        await db.SaveChangesAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task SignIn_CorrectPassword_ReturnsUser()
    {
        var user = await SignIn(Email, Password);

        Assert.Equal(Email, user?.Email);
    }

    [Theory]
    [InlineData(Email, "wrong-password")] // SI1
    [InlineData(Email, "")]
    [InlineData(Email, "CORRECT-PASSWORD")]
    [InlineData(Email, "correct-password ")] // X4
    [InlineData("nobody@devmail.test", Password)] // SI1
    public async Task SignIn_InvalidCredentials_Throws(string email, string password)
    {
        await Assert.ThrowsAsync<ValidationException>(() => SignIn(email, password));
    }

    [Fact]
    public async Task SignIn_MixedCaseEmailWithSpaces_ReturnsUser() // SU4
    {
        var user = await SignIn(" User@DevMail.TEST ", Password);

        Assert.Equal(Email, user?.Email);
    }

    private async Task<UsersEntity?> SignIn(string email, string password)
    {
        await using var db = postgres.CreateContext();
        return await new AuthService(db).SignInAsync(email, password, default);
    }
}
