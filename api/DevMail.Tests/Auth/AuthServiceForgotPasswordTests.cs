using DevMail.Auth;
using DevMail.Users.Entities;
using FluentValidation;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace DevMail.Tests.Auth;

// Expectations come from api/.plans/auth.md, not from the current implementation.
public sealed class AuthServiceForgotPasswordTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const string Email = "user@devmail.test";
    private const string Password = "old-password";
    private const string NewPassword = "new-password ";
    private static readonly PasswordHasher<UsersEntity> Hasher = new();

    public async Task InitializeAsync()
    {
        await using var db = postgres.CreateContext();
        await db.Users.ExecuteDeleteAsync();

        var user = new UsersEntity { Email = Email, Name = "Seed", Password = "" };
        user.Password = Hasher.HashPassword(user, Password);
        db.Add(user);
        await db.SaveChangesAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task ForgotPassword_KnownEmail_ReplacesPassword() // X4
    {
        await ForgotPassword(Email);

        var user = await SingleUser();
        Assert.True(Verifies(user, NewPassword));
        Assert.False(Verifies(user, NewPassword.Trim()));
        Assert.False(Verifies(user, Password));
    }

    [Fact]
    public async Task ForgotPassword_KnownEmail_StampsUpdatedAt()
    {
        var before = DateTime.UtcNow.AddSeconds(-1);

        await ForgotPassword(Email);

        var updatedAt = (await SingleUser()).UpdatedAt;
        Assert.NotNull(updatedAt);
        Assert.InRange(updatedAt.Value, before, DateTime.UtcNow.AddSeconds(1));
    }

    [Fact]
    public async Task ForgotPassword_MixedCaseEmailWithSpaces_FindsAccount() // SU4
    {
        await ForgotPassword(" User@DevMail.TEST ");

        Assert.True(Verifies(await SingleUser(), NewPassword));
    }

    [Fact]
    public async Task ForgotPassword_UnknownEmail_ThrowsAndChangesNothing() // RP1
    {
        await Assert.ThrowsAsync<ValidationException>(() => ForgotPassword("nobody@devmail.test"));

        var user = await SingleUser();
        Assert.True(Verifies(user, Password));
        Assert.Null(user.UpdatedAt);
    }

    private async Task<UsersEntity?> ForgotPassword(string email)
    {
        await using var db = postgres.CreateContext();
        return await new AuthService(db).ForgotPassword(email, NewPassword, default);
    }

    private async Task<UsersEntity> SingleUser()
    {
        await using var db = postgres.CreateContext();
        return Assert.Single(await db.Users.ToListAsync());
    }

    private static bool Verifies(UsersEntity user, string password) =>
        Hasher.VerifyHashedPassword(user, user.Password, password) != PasswordVerificationResult.Failed;
}
