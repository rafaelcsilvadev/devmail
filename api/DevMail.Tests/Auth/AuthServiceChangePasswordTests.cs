using DevMail.Auth;
using DevMail.Users.Entities;
using FluentValidation;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace DevMail.Tests.Auth;

// Expectations come from api/.plans/auth.md, not from the current implementation.
public sealed class AuthServiceChangePasswordTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const string Email = "user@devmail.test";
    private const string Password = "old-password";
    private const string NewPassword = "new-password ";
    private static readonly PasswordHasher<UsersEntity> Hasher = new();
    private Guid _userId;

    public async Task InitializeAsync()
    {
        await using var db = postgres.CreateContext();
        await db.Users.ExecuteDeleteAsync();

        var user = new UsersEntity { Email = Email, Name = "Seed", Password = "" };
        user.Password = Hasher.HashPassword(user, Password);
        db.Add(user);
        await db.SaveChangesAsync();
        _userId = user.Id;
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task ChangePassword_CorrectCurrentPassword_ReplacesPassword() // X4
    {
        await ChangePassword(_userId);

        var user = await SingleUser();
        Assert.True(Verifies(user, NewPassword));
        Assert.False(Verifies(user, NewPassword.Trim()));
        Assert.False(Verifies(user, Password));
    }

    [Fact]
    public async Task ChangePassword_CorrectCurrentPassword_StampsUpdatedAt()
    {
        var before = DateTime.UtcNow.AddSeconds(-1);

        await ChangePassword(_userId);

        var updatedAt = (await SingleUser()).UpdatedAt;
        Assert.NotNull(updatedAt);
        Assert.InRange(updatedAt.Value, before, DateTime.UtcNow.AddSeconds(1));
    }

    [Fact]
    public async Task ChangePassword_WrongCurrentPassword_ThrowsAndChangesNothing()
    {
        await Assert.ThrowsAsync<ValidationException>(() => ChangePassword(_userId, "wrong-password"));

        await AssertUnchanged();
    }

    [Fact]
    public async Task ChangePassword_UnknownUser_ThrowsAndChangesNothing()
    {
        await Assert.ThrowsAsync<ValidationException>(() => ChangePassword(Guid.NewGuid()));

        await AssertUnchanged();
    }

    private async Task<UsersEntity> ChangePassword(Guid userId, string currentPassword = Password)
    {
        await using var db = postgres.CreateContext();
        return await new AuthService(db).ChangePasswordAsync(
            userId, newPassword: NewPassword, currentPassword: currentPassword, default);
    }

    private async Task AssertUnchanged()
    {
        var user = await SingleUser();
        Assert.True(Verifies(user, Password));
        Assert.Null(user.UpdatedAt);
    }

    private async Task<UsersEntity> SingleUser()
    {
        await using var db = postgres.CreateContext();
        return Assert.Single(await db.Users.ToListAsync());
    }

    private static bool Verifies(UsersEntity user, string password) =>
        Hasher.VerifyHashedPassword(user, user.Password, password) != PasswordVerificationResult.Failed;
}
